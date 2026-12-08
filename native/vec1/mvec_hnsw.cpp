#include "hnswlib/hnswlib.h"

#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <memory>

#ifdef MVEC_HNSW_AVX2
float mvec_hnsw_distance_avx2(const void *, const void *, const void *);
#endif

#if defined(_WIN32)
#define MVEC_EXPORT extern "C" __declspec(dllexport)
#else
#define MVEC_EXPORT extern "C" __attribute__((visibility("default")))
#endif

namespace {

constexpr std::size_t graph_degree = 16;
constexpr std::size_t build_effort = 128;
constexpr std::size_t min_capacity = 256;

class GraphSpace final : public hnswlib::SpaceInterface<float> {
    hnswlib::InnerProductSpace fallback;
    hnswlib::DISTFUNC<float> distance;

public:
    explicit GraphSpace(std::size_t dimensions) : fallback(dimensions), distance(fallback.get_dist_func()) {
#ifdef MVEC_HNSW_AVX2
        static const bool avx2 = [] {
            if (!AVXCapable())
                return false;
            int regs[4];
            cpuid(regs, 0, 0);
            if (regs[0] < 7)
                return false;
            cpuid(regs, 1, 0);
            if (!(regs[2] & (1 << 12)))
                return false;
            cpuid(regs, 7, 0);
            return (regs[1] & (1 << 5)) != 0;
        }();
        if (avx2 && dimensions >= 32)
            distance = mvec_hnsw_distance_avx2;
#endif
    }

    std::size_t get_data_size() override { return fallback.get_data_size(); }
    hnswlib::DISTFUNC<float> get_dist_func() override { return distance; }
    void *get_dist_func_param() override { return fallback.get_dist_func_param(); }
};

struct Graph {
    GraphSpace space;
    hnswlib::HierarchicalNSW<float> index;
    std::size_t limit;

    Graph(std::size_t dimensions, std::size_t capacity, std::size_t max_points)
        : space(dimensions), index(&space, capacity, graph_degree, build_effort, 100, true),
          limit(max_points) {}

    Graph(std::size_t dimensions, std::size_t capacity, std::size_t max_points,
          const std::filesystem::path &path)
        : space(dimensions), index(&space), limit(max_points) {
        index.allow_replace_deleted_ = true;
        index.loadIndex(path, &space, capacity);
        if (index.getMaxElements() > limit
            || index.size_data_per_element_ != dimensions * sizeof(float) + index.offsetData_ + sizeof(hnswlib::labeltype))
            throw std::runtime_error("HNSW checkpoint has incompatible dimensions or capacity");
    }
};

} // namespace

MVEC_EXPORT void *mvec_hnsw_create(int dimensions, int points, int limit) noexcept {
    if (dimensions < 1 || points < 0 || limit < 1 || points > limit)
        return nullptr;
    const auto count = static_cast<std::size_t>(points);
    const auto max_points = static_cast<std::size_t>(limit);
    try {
        return new Graph(dimensions, std::min(max_points, count + std::max(count / 8, min_capacity)), max_points);
    } catch (...) {
        return nullptr;
    }
}

MVEC_EXPORT void mvec_hnsw_free(void *handle) noexcept {
    delete static_cast<Graph *>(handle);
}

MVEC_EXPORT void *mvec_hnsw_load(int dimensions, int points, int limit, const char *path) noexcept {
    if (dimensions < 1 || points < 0 || limit < 1 || points > limit || path == nullptr)
        return nullptr;
    const auto count = static_cast<std::size_t>(points);
    const auto cap = static_cast<std::size_t>(limit);
    try {
        return new Graph(dimensions, std::min(cap, count + std::max(count / 8, min_capacity)), cap,
                         std::filesystem::u8path(path));
    } catch (...) {
        return nullptr;
    }
}

MVEC_EXPORT int mvec_hnsw_save(void *handle, const char *path) noexcept {
    try {
        static_cast<Graph *>(handle)->index.saveIndexToPath(std::filesystem::u8path(path));
        return 0;
    } catch (...) {
        return -1;
    }
}

// Bootstrap has unique labels and pre-sized storage, so builders can insert concurrently.
MVEC_EXPORT int mvec_hnsw_build_add(void *handle, std::int64_t id, const float *data) noexcept {
    try {
        static_cast<Graph *>(handle)->index.addPoint(data, static_cast<hnswlib::labeltype>(id));
        return 0;
    } catch (...) {
        return -1;
    }
}

// All mutations are owned by one updater. Published searches can share a read lock.
MVEC_EXPORT int mvec_hnsw_upsert(void *handle, std::int64_t id, const float *data) noexcept {
    auto &g = *static_cast<Graph *>(handle);
    auto &index = g.index;
    const auto label = static_cast<hnswlib::labeltype>(id);
    try {
        const auto found = index.label_lookup_.find(label);
        if (found != index.label_lookup_.end()) {
            if (index.isMarkedDeleted(found->second)) {
                index.unmarkDelete(label);
                index.addPoint(data, label);
                return 1;
            }
            // A live embedding row's bytes are immutable until it is retired.
            return 0;
        }
        const auto capacity = index.getMaxElements();
        if (index.getCurrentElementCount() == capacity && index.getDeletedCount() == 0) {
            if (capacity == g.limit)
                return -1;
            index.resizeIndex(std::min(g.limit, capacity + std::max(capacity / 2, min_capacity)));
        }
        index.addPoint(data, label, true);
        return 1;
    } catch (...) {
        return -1;
    }
}

MVEC_EXPORT int mvec_hnsw_remove(void *handle, std::int64_t id) noexcept {
    auto &index = static_cast<Graph *>(handle)->index;
    const auto label = static_cast<hnswlib::labeltype>(id);
    try {
        const auto found = index.label_lookup_.find(label);
        if (found != index.label_lookup_.end() && !index.isMarkedDeleted(found->second)) {
            index.markDelete(label);
            return 1;
        }
        return 0;
    } catch (...) {
        return -1;
    }
}

MVEC_EXPORT int mvec_hnsw_search(void *handle, const float *query, int limit, int effort,
                                std::int64_t *ids, float *distances) noexcept {
    if (limit < 1 || effort < 1)
        return 0;
    auto &index = static_cast<Graph *>(handle)->index;
    try {
        auto hits = index.searchKnnWithEf(query, static_cast<std::size_t>(limit), static_cast<std::size_t>(effort));
        const auto count = static_cast<int>(hits.size());
        for (auto i = count; i > 0; --i) {
            const auto &hit = hits.top();
            ids[i - 1] = static_cast<std::int64_t>(hit.second);
            distances[i - 1] = hit.first;
            hits.pop();
        }
        return count;
    } catch (...) {
        return -1;
    }
}

#include <cstddef>
#include <immintrin.h>

// Keep this kernel in the AVX2 object. The graph and runtime feature selector
// must not gain an AVX2 requirement on older x64 machines.
float mvec_hnsw_distance_avx2(const void *first, const void *second, const void *parameter) {
    const auto *a = static_cast<const float *>(first);
    const auto *b = static_cast<const float *>(second);
    const auto count = *static_cast<const std::size_t *>(parameter);
    __m256 p0 = _mm256_setzero_ps(), p1 = p0, p2 = p0, p3 = p0;
    std::size_t i = 0;
    for (; count - i >= 32; i += 32) {
        p0 = _mm256_fmadd_ps(_mm256_loadu_ps(a + i), _mm256_loadu_ps(b + i), p0);
        p1 = _mm256_fmadd_ps(_mm256_loadu_ps(a + i + 8), _mm256_loadu_ps(b + i + 8), p1);
        p2 = _mm256_fmadd_ps(_mm256_loadu_ps(a + i + 16), _mm256_loadu_ps(b + i + 16), p2);
        p3 = _mm256_fmadd_ps(_mm256_loadu_ps(a + i + 24), _mm256_loadu_ps(b + i + 24), p3);
    }
    p0 = _mm256_add_ps(_mm256_add_ps(p0, p1), _mm256_add_ps(p2, p3));
    for (; count - i >= 8; i += 8)
        p0 = _mm256_fmadd_ps(_mm256_loadu_ps(a + i), _mm256_loadu_ps(b + i), p0);
    __m128 sum = _mm_add_ps(_mm256_castps256_ps128(p0), _mm256_extractf128_ps(p0, 1));
    if (count - i >= 4) {
        sum = _mm_fmadd_ps(_mm_loadu_ps(a + i), _mm_loadu_ps(b + i), sum);
        i += 4;
    }
    sum = _mm_add_ps(sum, _mm_movehl_ps(sum, sum));
    sum = _mm_add_ss(sum, _mm_shuffle_ps(sum, sum, 1));
    float dot = _mm_cvtss_f32(sum);
    for (; i < count; ++i)
        dot += a[i] * b[i];
    return 1.0f - dot;
}

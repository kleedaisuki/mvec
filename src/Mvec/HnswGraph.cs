using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Mvec;

internal sealed partial class HnswGraph : IDisposable
{
    private readonly GraphHandle graph;
    private readonly int bytes;

    public HnswGraph(int dimensions, int count, int limit) : this(dimensions, Create(dimensions, count, limit)) { }

    private HnswGraph(int dimensions, GraphHandle graph)
    {
        this.graph = graph;
        bytes = checked(dimensions * sizeof(float));
    }

    public static HnswGraph Load(int dimensions, int count, int limit, string path) =>
        new(dimensions, LoadCheckpoint(dimensions, count, limit, path));

    public bool Save(string path) => Save(graph, path) == 0;

    public bool IsAvailable => !graph.IsInvalid;
    public int VectorBytes => bytes;

    public unsafe void BuildAdd(long id, byte[] vector)
    {
        if (vector.Length != bytes)
            throw new InvalidDataException("Indexed embedding does not match the HNSW dimensions.");
        fixed (byte* data = vector)
            if (BuildAdd(graph, id, data) != 0)
                throw new IOException("HNSW could not build the index within its capacity.");
    }

    public unsafe bool Add(long id, byte[] vector)
    {
        if (vector.Length != bytes)
            throw new InvalidDataException("Indexed embedding does not match the HNSW dimensions.");
        fixed (byte* data = vector)
        {
            var result = Upsert(graph, id, data);
            return result >= 0 ? result != 0 : throw new IOException("HNSW could not add an embedding within its capacity.");
        }
    }

    public bool Delete(long id)
    {
        var result = Remove(graph, id);
        return result >= 0 ? result != 0 : throw new IOException("HNSW could not remove an embedding.");
    }

    public unsafe int Search(byte[] vector, Span<long> ids, Span<float> distances, int effort)
    {
        if (vector.Length != bytes || ids.Length != distances.Length)
            throw new ArgumentException("HNSW query buffers do not match the index.");
        fixed (byte* query = vector)
        fixed (long* resultIds = ids)
        fixed (float* resultDistances = distances)
            return Search(graph, query, ids.Length, effort, resultIds, resultDistances);
    }

    public void Dispose() => graph.Dispose();

    private const string Library = "mvec_hnsw";

    [LibraryImport(Library, EntryPoint = "mvec_hnsw_create")]
    private static partial GraphHandle Create(int dimensions, int count, int limit);

    [LibraryImport(Library, EntryPoint = "mvec_hnsw_free")]
    private static partial void Free(IntPtr graph);

    [LibraryImport(Library, EntryPoint = "mvec_hnsw_load", StringMarshalling = StringMarshalling.Utf8)]
    private static partial GraphHandle LoadCheckpoint(int dimensions, int count, int limit, string path);

    [LibraryImport(Library, EntryPoint = "mvec_hnsw_save", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Save(GraphHandle graph, string path);

    [LibraryImport(Library, EntryPoint = "mvec_hnsw_upsert")]
    private static unsafe partial int Upsert(GraphHandle graph, long id, byte* vector);

    [LibraryImport(Library, EntryPoint = "mvec_hnsw_build_add")]
    private static unsafe partial int BuildAdd(GraphHandle graph, long id, byte* vector);

    [LibraryImport(Library, EntryPoint = "mvec_hnsw_remove")]
    private static partial int Remove(GraphHandle graph, long id);

    [LibraryImport(Library, EntryPoint = "mvec_hnsw_search")]
    private static unsafe partial int Search(GraphHandle graph, byte* query, int limit, int effort, long* ids, float* distances);

    private sealed class GraphHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() { Free(handle); return true; }
    }
}

namespace Mvec;

internal static class SearchPolicies
{
    public static bool IsAlgorithm(string? value) => value is "exact" or "ann" or "hnsw" or "auto";

    public static bool IsStorage(string? value) => value is "fresh" or "snapshot" or "auto";
}

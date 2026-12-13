using LakeUI;

internal static class GpuCacheBudgetTests
{
    internal static void Run()
    {
        Require(D3D_GpuMemoryBudget.CalculateEffectiveCacheBudget(128, 16_000, 256, 64, 256) == 128,
            "The configured cache limit must remain authoritative when WDDM has ample headroom.");
        Require(D3D_GpuMemoryBudget.CalculateEffectiveCacheBudget(128, 128, 112, 64, 16) == 64,
            "WDDM pressure must reduce the evictable cache target while preserving the tracked working set.");
        Require(D3D_GpuMemoryBudget.CalculateEffectiveCacheBudget(128, 128, 200, 64, 16) == 0,
            "A saturated WDDM budget must stop retaining evictable cache entries.");
        Require(D3D_GpuMemoryBudget.CalculateEffectiveTotalBudget(0, 77) == 77,
            "A zero cache budget must preserve the required non-evictable rendering working set.");
        Require(D3D12_TextureCache.CanCacheVariant(128, 128), "A texture that fits the budget must be cacheable.");
        Require(!D3D12_TextureCache.CanCacheVariant(129, 128),
            "An oversized texture variant must be rejected before replacing the cached family member.");
        Require(!D3D12_TextureCache.CanCacheVariant(0, 128), "An empty texture must not be published to the cache.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

namespace Core.ApplicationLayer.Pipelines.Cachings.Concretions.CacheBehaviors;

/// <summary>A fixed set of async locks picked by key hash, so memory stays bounded however many keys there are.</summary>
internal sealed class StripedLocks
{
    private const int StripeCount = 64;

    private readonly SemaphoreSlim[] _stripes = [.. Enumerable.Range(0, StripeCount).Select(_ => new SemaphoreSlim(1, 1))];

    /// <summary>Edits of a JSON group entry; shared by the adding behavior and the remover so they take turns.</summary>
    public static StripedLocks Groups { get; } = new();

    public SemaphoreSlim For(string key) => _stripes[(int)((uint)StringComparer.Ordinal.GetHashCode(key) % StripeCount)];
}

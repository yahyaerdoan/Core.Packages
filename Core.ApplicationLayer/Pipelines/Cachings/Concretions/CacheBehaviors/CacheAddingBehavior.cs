using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using Core.ApplicationLayer.Pipelines.Cachings.Abstractions;
using Core.ApplicationLayer.Pipelines.Cachings.Concretions.CacheSettings;
using Core.PersistenceLayer.MultiTenancy;
using MediatR;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ResultHandler.Core.Abstractions;
using StackExchange.Redis;

namespace Core.ApplicationLayer.Pipelines.Cachings.Concretions.CacheBehaviors;

/// <summary>Caches a successful response under the request's key. With an <see cref="ITenantContext"/> registered, keys are scoped to the tenant
/// and an unknown tenant skips the cache.</summary>
public partial class CacheAddingBehavior<TRequest, TResponse>(IDistributedCache distributedCache, IOptions<CacheSetting> cacheSettings, ILogger<CacheAddingBehavior<TRequest, TResponse>> logger, IConnectionMultiplexer? redisConnectionMultiplexer = null, ITenantContext? tenantContext = null)
    : IPipelineBehavior<TRequest, TResponse> where TRequest : IRequest<TResponse>, ICacheAddRequest
{
    private static readonly StripedLocks s_keyLocks = new();

    private readonly CacheSetting _cacheSettings = cacheSettings.Value;

    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        if (request.ByPassCache || TenantCacheKeys.Prefix(tenantContext) is not string prefix)
        {
            return await next(cancellationToken);
        }

        string cacheKey = prefix + request.CacheKey;
        string? cacheGroupKey = request.CacheGroupKey is string groupKey ? prefix + groupKey : null;

        byte[]? cachedResponse = await distributedCache.GetAsync(cacheKey, cancellationToken);

        if (cachedResponse != null && TryDeserialize(cachedResponse, cacheKey, out TResponse? deserializedResponse))
        {
            LogFetchedFromCache(cacheKey);
            return deserializedResponse;
        }

        SemaphoreSlim localLock = s_keyLocks.For(cacheKey);
        await localLock.WaitAsync(cancellationToken);
        try
        {
            cachedResponse = await distributedCache.GetAsync(cacheKey, cancellationToken);
            if (cachedResponse != null && TryDeserialize(cachedResponse, cacheKey, out TResponse? doubleCheckedResponse))
            {
                LogFetchedFromCache(cacheKey);
                return doubleCheckedResponse;
            }

            return redisConnectionMultiplexer is IConnectionMultiplexer redis
                ? await HandleWithDistributedLockAsync(request, cacheKey, cacheGroupKey, redis, next, cancellationToken)
                : await GetResponseAndAddToCache(request, cacheKey, cacheGroupKey, next, cancellationToken);
        }
        finally
        {
            _ = localLock.Release();
        }
    }

    private async Task<TResponse> HandleWithDistributedLockAsync(TRequest request, string cacheKey, string? cacheGroupKey, IConnectionMultiplexer redis, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        IDatabase redisDatabase = redis.GetDatabase();
        string lockKey = $"lock:{cacheKey}";
        string lockToken = Guid.NewGuid().ToString("N");
        TimeSpan lockTimeout = TimeSpan.FromSeconds(_cacheSettings.DistributedLockTimeoutInSeconds);

        bool lockAcquired = await redisDatabase.StringSetAsync(lockKey, lockToken, lockTimeout, When.NotExists);

        if (!lockAcquired)
        {
            TimeSpan pollInterval = TimeSpan.FromMilliseconds(100);
            DateTime deadline = DateTime.UtcNow.Add(lockTimeout);

            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(pollInterval, cancellationToken);

                byte[]? cachedResponse = await distributedCache.GetAsync(cacheKey, cancellationToken);
                if (cachedResponse != null && TryDeserialize(cachedResponse, cacheKey, out TResponse? deserializedResponse))
                {
                    LogFetchedFromCache(cacheKey);
                    return deserializedResponse;
                }
            }

            return await next(cancellationToken);
        }

        try
        {
            return await GetResponseAndAddToCache(request, cacheKey, cacheGroupKey, next, cancellationToken);
        }
        finally
        {
            const string releaseScript = "if redis.call('get', KEYS[1]) == ARGV[1] then return redis.call('del', KEYS[1]) else return 0 end";
            _ = await redisDatabase.ScriptEvaluateAsync(releaseScript, [lockKey], [lockToken]);
        }
    }

    private bool TryDeserialize(byte[] cachedResponse, string cacheKey, [NotNullWhen(true)] out TResponse? value)
    {
        string json = Encoding.UTF8.GetString(cachedResponse);
        try
        {
            value = JsonSerializer.Deserialize<TResponse>(json);
            if (value is IOperationResult { IsSuccessful: false })
            {
                LogIgnoredCachedFailure(cacheKey);
                value = default;
                return false;
            }

            return value is not null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            LogFailedToDeserializeCache(cacheKey, ex);
            value = default;
            return false;
        }
    }

    private async Task<TResponse> GetResponseAndAddToCache(TRequest request, string cacheKey, string? cacheGroupKey, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        TResponse response = await next(cancellationToken);

        if (response is IOperationResult { IsSuccessful: false })
        {
            LogSkippedFailedResponse(cacheKey);
            return response;
        }

        TimeSpan slidingExpiration = request.SlidingExpiration ?? TimeSpan.FromDays(_cacheSettings.SlidingExpiration);
        TimeSpan absoluteCap = TimeSpan.FromDays(_cacheSettings.AbsoluteExpirationCapInDays);

        DistributedCacheEntryOptions distributedCacheEntryOptions = new()
        {
            SlidingExpiration = slidingExpiration,
            AbsoluteExpirationRelativeToNow = absoluteCap
        };

        byte[] serializedData = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(response));

        await distributedCache.SetAsync(cacheKey, serializedData, distributedCacheEntryOptions, cancellationToken);

        LogAddedToCache(cacheKey);

        if (cacheGroupKey is not null)
        {
            await AddCacheKeyToGroup(cacheGroupKey, cacheKey, absoluteCap, cancellationToken);
        }

        return response;
    }

    /// <summary>Lives to the absolute cap: reads keep members alive but not the group, and an expired group clears nothing.</summary>
    private async Task AddCacheKeyToGroup(string cacheGroupKey, string cacheKey, TimeSpan groupLifetime, CancellationToken cancellationToken)
    {
        if (redisConnectionMultiplexer is IConnectionMultiplexer redis)
        {
            await AddCacheKeyToGroupAtomicAsync(redis, cacheGroupKey, cacheKey, groupLifetime);
            return;
        }

        await AddCacheKeyToGroupBestEffortAsync(cacheGroupKey, cacheKey, groupLifetime, cancellationToken);
    }

    private static async Task AddCacheKeyToGroupAtomicAsync(IConnectionMultiplexer redis, string cacheGroupKey, string cacheKey, TimeSpan groupLifetime)
    {
        IDatabase redisDatabase = redis.GetDatabase();
        string groupSetKey = CacheGroupKeys.Members(cacheGroupKey);

        _ = await redisDatabase.SetAddAsync(groupSetKey, cacheKey);
        _ = await redisDatabase.KeyExpireAsync(groupSetKey, groupLifetime);
    }

    /// <summary>Read-modify-write under the group's lock; atomic within one process, best effort across several.</summary>
    private async Task AddCacheKeyToGroupBestEffortAsync(string cacheGroupKey, string cacheKey, TimeSpan groupLifetime, CancellationToken cancellationToken)
    {
        SemaphoreSlim groupLock = StripedLocks.Groups.For(cacheGroupKey);
        await groupLock.WaitAsync(cancellationToken);
        try
        {
            byte[]? cacheGroupCache = await distributedCache.GetAsync(cacheGroupKey, cancellationToken);

            HashSet<string> cacheKeysInGroup = cacheGroupCache != null
                ? JsonSerializer.Deserialize<HashSet<string>>(Encoding.UTF8.GetString(cacheGroupCache)) ?? []
                : [];

            _ = cacheKeysInGroup.Add(cacheKey);

            DistributedCacheEntryOptions groupOptions = new() { AbsoluteExpirationRelativeToNow = groupLifetime };
            await distributedCache.SetAsync(cacheGroupKey, JsonSerializer.SerializeToUtf8Bytes(cacheKeysInGroup), groupOptions, cancellationToken);
        }
        finally
        {
            _ = groupLock.Release();
        }

        LogAddedToCacheGroup(cacheGroupKey);
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Fetched from Cache -> {CacheKey}")]
    private partial void LogFetchedFromCache(string cacheKey);

    [LoggerMessage(EventId = 5, Level = LogLevel.Warning, Message = "Failed to deserialize cached response -> {CacheKey}, falling back to a fresh fetch")]
    private partial void LogFailedToDeserializeCache(string cacheKey, Exception exception);

    [LoggerMessage(EventId = 6, Level = LogLevel.Information, Message = "Skipped caching a failed response -> {CacheKey}")]
    private partial void LogSkippedFailedResponse(string cacheKey);

    [LoggerMessage(EventId = 7, Level = LogLevel.Information, Message = "Ignored a cached failed response, falling back to a fresh fetch -> {CacheKey}")]
    private partial void LogIgnoredCachedFailure(string cacheKey);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Added to Cache -> {CacheKey}")]
    private partial void LogAddedToCache(string cacheKey);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "Added to Cache -> {CacheGroupKey}")]
    private partial void LogAddedToCacheGroup(string? cacheGroupKey);
}
using System.Collections.Concurrent;
using System.Text.Json;
using OMniX.Core.Helpers;
using OMniX.Core.Services.GameBanana.ApiModels;
using OMniX.Core.Services.GameBanana.Models;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace OMniX.Core.Services.GameBanana;

/// <summary>
/// A Higher level service that provides functionality to interact with GameBanana. That uses caching to reduce the number of API calls.
/// </summary>
public sealed class GameBananaCoreService(
    IServiceProvider serviceProvider,
    ILogger logger,
    ModArchiveRepository modArchiveRepository)
{
    private readonly IServiceProvider _serviceProvider = serviceProvider;
    private readonly ILogger _logger = logger.ForContext<GameBananaCoreService>();
    private readonly ModArchiveRepository _modArchiveRepository = modArchiveRepository;

    private readonly ApiGameBananaCache _cache = new(cacheDuration: TimeSpan.FromMinutes(10));
    private readonly ConcurrentDictionary<Uri, DownloadHandle> _downloadHandles = new();


    private IApiGameBananaClient CreateApiGameBananaClient() =>
        _serviceProvider.GetRequiredService<IApiGameBananaClient>();

    /// <summary>
    /// Checks if the GameBanana API is reachable
    /// </summary>
    public async Task<bool> HealthCheckAsync(CancellationToken ct = default)
    {
        var apiGameBananaClient = CreateApiGameBananaClient();

        return await apiGameBananaClient.HealthCheckAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     按游戏搜索 / 浏览 GameBanana 的 Mod（商店用）。
    ///     先读磁盘快照秒开，再后台刷新；刷新成功覆盖快照，失败则沿用旧数据。
    /// </summary>
    public async Task<ApiModSearchResult?> SearchModsAsync(int gameId, string? query, int page = 1,
        int perPage = 24, string? sort = null, int? categoryId = null, CancellationToken ct = default,
        bool bypassCache = false)
    {
        var key = SearchSnapshotKey(gameId, query, page, perPage, sort, categoryId);
        // 切分类 / 点「刷新」时绕过磁盘快照：旧快照可能是上个版本写错分类时
        // 留下的，用户会看到「卡片还是别的角色」。网络失败才按当前分类回退。
        var snapshot = bypassCache ? null : LoadSnapshot(key);

        try
        {
            var apiGameBananaClient = CreateApiGameBananaClient();
            var fresh = await apiGameBananaClient.SearchModsAsync(gameId, query, page, perPage, sort, categoryId, ct)
                .ConfigureAwait(false);
            if (fresh is not null)
            {
                SaveSnapshot(key, fresh);
                return fresh;
            }

            // 强制刷新时宁可报错也不拿旧快照糊弄（上层会显示错误态 + 重试）
            return bypassCache ? null : snapshot;
        }
        catch when (!bypassCache && snapshot is not null)
        {
            // 网络失败但有旧快照：显示旧数据，保证商店可用
            return snapshot;
        }
    }

    /// <summary>
    ///     二开：「本周最受欢迎」区块 —— 拉游戏最近动态（Subfeed，外网慢所以只拉 3 页），
    ///     只留 Mod 记录，按浏览量降序取前若干个。
    ///     GB apiv11 没有公开的周榜排序（Generic_Time / BestOf 都不存在），
    ///     这是客户端侧的近似实现。结果缓存 30 分钟，页面秒显。
    /// </summary>
    public async Task<IReadOnlyList<ApiModSearchRecord>> GetWeeklyPopularAsync(
        int gameId, int limit = 12, int feedPages = 3, CancellationToken ct = default,
        bool forceRefresh = false)
    {
        // 「查看全部」/「刷新」带 forceRefresh：跳过 30 分钟缓存重新拉，
        // 避免用户以为「点了没刷新」。缓存里存完整榜单，按本次 limit 截断返回。
        var cached = forceRefresh ? null : LoadWeeklySnapshot(gameId);
        if (cached is { Count: > 0 })
        {
            return cached.Take(limit).ToList();
        }

        var records = new List<ApiModSearchRecord>();
        for (var page = 1; page <= feedPages; page++)
        {
            var feed = await CreateApiGameBananaClient()
                .GetSubfeedAsync(gameId, page, 15, ct).ConfigureAwait(false);
            if (feed is null || feed.Records.Count == 0)
            {
                break;
            }

            records.AddRange(feed.Records.Where(r => r.ModelName == "Mod" && r.Id > 0));
        }

        var popular = records
            .DistinctBy(r => r.Id)
            .OrderByDescending(r => r.ViewCount ?? 0)
            .ThenByDescending(r => r.LikeCount ?? 0)
            // 缓存始终留一份完整榜单（至少 60 条），首页横排取前 12、
            // 「查看全部」取 60，共用同一份 30 分钟快照。
            .Take(Math.Max(limit, 60))
            .ToList();

        SaveWeeklySnapshot(gameId, popular);
        return popular.Take(limit).ToList();
    }

    /// <summary>周榜快照：30 分钟过期。</summary>
    private static string WeeklySnapshotPath(int gameId) =>
        Path.Combine(CacheRootDirectory, "snapshots", $"weekly_{gameId}.json");

    private static List<ApiModSearchRecord>? LoadWeeklySnapshot(int gameId)
    {
        try
        {
            var path = WeeklySnapshotPath(gameId);
            if (!File.Exists(path) || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromMinutes(30))
            {
                return null;
            }
            return JsonSerializer.Deserialize<List<ApiModSearchRecord>>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    private static void SaveWeeklySnapshot(int gameId, List<ApiModSearchRecord> records)
    {
        try
        {
            Directory.CreateDirectory(SnapshotDirectory);
            File.WriteAllText(WeeklySnapshotPath(gameId), JsonSerializer.Serialize(records));
        }
        catch (Exception e)
        {
            Log.ForContext<GameBananaCoreService>().Debug(e, "GameBanana 周榜快照写入失败");
        }
    }

    /// <summary>
    ///     二开：「打开秒显」用的缓存读取 —— 只读磁盘快照、不发网络请求。
    ///     页面打开时先用它渲染上次的数据，再后台调 <see cref="SearchModsAsync"/> 刷新。
    /// </summary>
    public ApiModSearchResult? TryGetCachedSearch(int gameId, string? query, int page = 1,
        int perPage = 24, string? sort = null, int? categoryId = null)
    {
        try
        {
            return LoadSnapshot(SearchSnapshotKey(gameId, query, page, perPage, sort, categoryId));
        }
        catch (Exception e)
        {
            _logger.Debug(e, "GameBanana 快照读取失败");
            return null;
        }
    }

    private static string SearchSnapshotKey(int gameId, string? query, int page, int perPage,
        string? sort, int? categoryId) =>
        $"{gameId}|{query ?? ""}|{page}|{perPage}|{sort ?? ""}|{categoryId?.ToString() ?? ""}";

    private static readonly string CacheRootDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OMniX", "GameBananaStore");

    private static readonly string SnapshotDirectory = Path.Combine(CacheRootDirectory, "snapshots");

    private static string SnapshotPath(string key)
    {
        var fileName = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(key)))[..16] + ".json";
        return Path.Combine(SnapshotDirectory, fileName);
    }

    private static ApiModSearchResult? LoadSnapshot(string key)
    {
        try
        {
            var path = SnapshotPath(key);
            if (!File.Exists(path) || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromDays(7))
            {
                return null;
            }
            return JsonSerializer.Deserialize<ApiModSearchResult>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    private static void SaveSnapshot(string key, ApiModSearchResult result)
    {
        try
        {
            Directory.CreateDirectory(SnapshotDirectory);
            File.WriteAllText(SnapshotPath(key), JsonSerializer.Serialize(result));
        }
        catch (Exception e)
        {
            Log.ForContext<GameBananaCoreService>().Debug(e, "GameBanana 快照写入失败");
        }
    }

    /// <summary>分类快照：磁盘保留 7 天，给「打开秒显」用。</summary>
    private static string CategorySnapshotPath(string key)
    {
        var fileName = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(key)))[..16] + ".json";
        return Path.Combine(CacheRootDirectory, "categories", fileName);
    }

    private static List<GbCategoryItem>? LoadCategorySnapshot(string key)
    {
        try
        {
            var path = CategorySnapshotPath(key);
            if (!File.Exists(path) || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromDays(7))
            {
                return null;
            }
            return JsonSerializer.Deserialize<List<GbCategoryItem>>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    private static void SaveCategorySnapshot(string key, IReadOnlyList<GbCategoryItem> items)
    {
        try
        {
            var path = CategorySnapshotPath(key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(items.ToList()));
        }
        catch (Exception e)
        {
            Log.ForContext<GameBananaCoreService>().Debug(e, "GameBanana 分类快照写入失败");
        }
    }

    /// <summary>
    ///     游戏的根分类（Skins / UI 等）。内存 10 分钟 + 磁盘长期快照：
    ///     外网慢，页面打开时先用磁盘那份把分类行画出来，再后台刷新覆盖。
    /// </summary>
    public async Task<IReadOnlyList<GbCategoryItem>> GetRootCategoriesAsync(int gameId, CancellationToken ct = default)
    {
        var cacheKey = $"rootcats:{gameId}";
        var cached = _cache.Get<List<GbCategoryItem>>(cacheKey);
        if (cached is not null)
        {
            return cached;
        }

        var snapshot = LoadCategorySnapshot(cacheKey);
        if (snapshot is not null)
        {
            _cache.Set(cacheKey, snapshot);
        }

        try
        {
            var apiGameBananaClient = CreateApiGameBananaClient();
            var items = await apiGameBananaClient.GetRootCategoriesAsync(gameId, ct).ConfigureAwait(false);
            _cache.Set(cacheKey, items.ToList());
            SaveCategorySnapshot(cacheKey, items);
            return items;
        }
        catch when (snapshot is not null)
        {
            // 网络失败但有旧快照：分类行照常显示，保证商店可用
            return snapshot;
        }
    }

    /// <summary>
    ///     根分类下的子分类（如 Skins 下的各角色）。缓存策略同根分类。
    /// </summary>
    public async Task<IReadOnlyList<GbCategoryItem>> GetSubCategoriesAsync(int categoryId, CancellationToken ct = default)
    {
        var cacheKey = $"subcats:{categoryId}";
        var cached = _cache.Get<List<GbCategoryItem>>(cacheKey);
        if (cached is not null)
        {
            return cached;
        }

        var snapshot = LoadCategorySnapshot(cacheKey);
        if (snapshot is not null)
        {
            _cache.Set(cacheKey, snapshot);
        }

        try
        {
            var apiGameBananaClient = CreateApiGameBananaClient();
            var items = await apiGameBananaClient.GetSubCategoriesAsync(categoryId, ct).ConfigureAwait(false);
            _cache.Set(cacheKey, items.ToList());
            SaveCategorySnapshot(cacheKey, items);
            return items;
        }
        catch when (snapshot is not null)
        {
            return snapshot;
        }
    }

    /// <summary>
    ///     下载网络图片字节（缩略图/头像/分类图标统一走这里，带上代理与限流重试）。
    ///     三级缓存：进程内字典（VM 层）→ 磁盘 → 网络；下载成功落盘，
    ///     同一 URL 的并发请求合并成一次，翻页/重进页面时秒出图。
    /// </summary>
    public async Task<byte[]> DownloadImageAsync(string url, CancellationToken ct = default)
    {
        var cached = LoadImageCache(url);
        if (cached is not null)
        {
            return cached;
        }

        var inFlight = _imageDownloads.GetOrAdd(url, FetchAndCacheImageAsync);
        try
        {
            return await inFlight.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (inFlight.IsCompleted)
            {
                _imageDownloads.TryRemove(url, out _);
            }
        }
    }

    private readonly ConcurrentDictionary<string, Task<byte[]>> _imageDownloads = new();

    private async Task<byte[]> FetchAndCacheImageAsync(string url)
    {
        var apiGameBananaClient = CreateApiGameBananaClient();
        var bytes = await apiGameBananaClient.GetImageAsync(url).ConfigureAwait(false);
        SaveImageCache(url, bytes);
        return bytes;
    }

    private static readonly string ImageCacheDirectory = Path.Combine(CacheRootDirectory, "images");

    private static string ImageCachePath(string url)
    {
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(url))).ToLowerInvariant();
        return Path.Combine(ImageCacheDirectory, hash + ".img");
    }

    private static byte[]? LoadImageCache(string url)
    {
        try
        {
            var path = ImageCachePath(url);
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch
        {
            return null;
        }
    }

    private static void SaveImageCache(string url, byte[] bytes)
    {
        try
        {
            Directory.CreateDirectory(ImageCacheDirectory);
            File.WriteAllBytes(ImageCachePath(url), bytes);
        }
        catch (Exception e)
        {
            Log.ForContext<GameBananaCoreService>().Debug(e, "GameBanana 图片缓存写入失败");
        }
    }

    /// <summary>
    /// Gets the profile of a mod from GameBanana. Uses caching to reduce the number of API calls.
    /// The return type <see cref="ModPageInfo"/> also contains mod files info <see cref="ModFileInfo"/>
    /// </summary>
    public async Task<ModPageInfo?> GetModProfileAsync(GbModId modId, CancellationToken ct = default)
    {
        var cachedModProfile = _cache.Get<ModPageInfo>(modId);

        if (cachedModProfile != null)
            return cachedModProfile;

        var apiGameBananaClient = CreateApiGameBananaClient();

        var apiModProfile = await apiGameBananaClient.GetModProfileAsync(modId, ct).ConfigureAwait(false);

        if (apiModProfile == null)
            return null;


        var modInfo = new ModPageInfo(apiModProfile);

        _cache.Set(modId, modInfo);

        return modInfo;
    }

    /// <summary>
    ///  Tries to get a locally cached mod archive by its MD5 hash
    /// </summary>
    public async Task<ModArchiveHandle?> GetLocalModArchiveByMd5HashAsync(string md5Hash,
        CancellationToken ct = default) =>
        await _modArchiveRepository.FirstOrDefaultAsync(modFile => modFile.MD5Hash == md5Hash, ct)
            .ConfigureAwait(false);

    /// <summary>
    /// Gets the files info of a mod from GameBanana. Uses caching to reduce the number of API calls. Is more lightweight than <see cref="GetModProfileAsync"/>>
    /// </summary>
    /// <param name="modId"></param>
    /// <param name="ignoreCache"></param>
    /// <param name="ct"></param>
    /// <returns></returns>
    public async Task<IReadOnlyList<ModFileInfo>?> GetModFilesInfoAsync(GbModId modId, bool ignoreCache = false,
        CancellationToken ct = default)
    {
        var apiGameBananaClient = CreateApiGameBananaClient();

        var modFilesInfo = await GetModFilesInfoAsync(apiGameBananaClient, modId, ignoreCache: ignoreCache, ct: ct)
            .ConfigureAwait(false);

        if (modFilesInfo == null)
            return null;

        return new List<ModFileInfo>(modFilesInfo.Files.Select(x => new ModFileInfo(x, modId)));
    }

    /// <summary>
    /// Makes requests in parallel
    /// </summary>
    public async Task<Dictionary<GbModFileId, bool>> ModFilesExists(
        IEnumerable<GbModFileId> modFileIdentifier, CancellationToken ct = default)
    {
        var apiGameBananaClient = CreateApiGameBananaClient();


        var results = new ConcurrentDictionary<GbModFileId, bool>();

        await Parallel.ForEachAsync(modFileIdentifier, ct, async (i, cancellationToken) =>
        {
            var modFileExists = _cache.Get<ExistsResult>(i.ModFileId);

            if (modFileExists is null)
            {
                var result = await apiGameBananaClient.ModFileExists(i, cancellationToken)
                    .ConfigureAwait(false);

                modFileExists = new ExistsResult { Exists = result };

                _cache.Set(i.ModFileId, modFileExists);
            }

            results[i] = modFileExists.Exists;
        }).ConfigureAwait(false);

        return new Dictionary<GbModFileId, bool>(results);
    }

    private class ExistsResult
    {
        public required bool Exists { get; init; }
    }

    private readonly AsyncLock _downloadLock = new();

    /// <summary>
    /// Downloads a mod from GameBanana. Uses caching to reduce the number of API calls and checks archive cache before downloading. Also checks for duplicate downloads.
    /// </summary>
    /// <param name="modFileIdentifier"></param>
    /// <param name="progress">An IProgress that can be used to monitor progress. Goes from 0 to 100</param>
    /// <param name="ct"></param>
    /// <returns>The Absolute path to the downloaded archive</returns>
    /// <exception cref="InvalidOperationException"></exception>
    public async Task<string> DownloadModAsync(GbModFileIdentifier modFileIdentifier, IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        var cachedDataUsed = true;
        var modFilesInfo = _cache.Get<ApiModFilesInfo>(modFileIdentifier.ModId);
        var apiGameBananaClient = CreateApiGameBananaClient();

        if (modFilesInfo is null)
        {
            modFilesInfo = await GetModFilesInfoAsync(apiGameBananaClient, modFileIdentifier.ModId, ct: ct)
                .ConfigureAwait(false);

            if (modFilesInfo == null)
                throw new InvalidOperationException($"Mod with id {modFileIdentifier.ModId} not found");

            cachedDataUsed = false;
        }

        var modFileInfo = modFilesInfo.Files.FirstOrDefault(x => x.FileId.ToString() == modFileIdentifier.ModFileId);
        if (modFileInfo is null)
        {
            if (cachedDataUsed)
                // Mod file not found in cache, try to get it directly from the API
                modFileInfo = (await GetModFilesInfoAsync(apiGameBananaClient, modFileIdentifier.ModId, true, ct)
                        .ConfigureAwait(false))
                    ?.Files.FirstOrDefault(x => x.FileId.ToString() == modFileIdentifier.ModFileId);

            if (modFileInfo is null)
                throw new InvalidOperationException($"Mod file with id {modFileIdentifier.ModFileId} not found");
        }


        var modArchiveHandle =
            await GetLocalModArchiveByMd5HashAsync(modFileInfo.Md5Checksum, ct).ConfigureAwait(false);

        if (modArchiveHandle != null)
            // Mod archive already exists locally
            return modArchiveHandle.FullName;

        var downloadUri = Uri.TryCreate(modFileInfo.DownloadUrl, UriKind.Absolute, out var parsedDownloadUrl)
            ? parsedDownloadUrl
            : null;
        Task<ModArchiveHandle> downloadTask;

        // Prevent duplicate downloads from the same url
        using (var _ = await _downloadLock.LockAsync(cancellationToken: ct).ConfigureAwait(false))
        {
            if (downloadUri is not null && _downloadHandles.TryGetValue(downloadUri, out var downloadHandle))
            {
                modArchiveHandle = await downloadHandle.DownloadTask.ConfigureAwait(false);
                return modArchiveHandle.FullName;
            }

            downloadTask = _modArchiveRepository.CreateAndTrackModArchiveAsync(
                async (fileStream) =>
                {
                    await apiGameBananaClient.DownloadModAsync(modFileIdentifier.ModFileId, fileStream, progress, ct)
                        .ConfigureAwait(false);
                    return modFileInfo.FileName;
                }, modFileIdentifier, cancellationToken: ct);

            if (downloadUri is not null)
            {
                var handle = new DownloadHandle()
                {
                    DownloadUri = downloadUri,
                    DownloadTask = downloadTask
                };

                _downloadHandles.AddOrUpdate(downloadUri, handle, (_, _) => handle);
            }
        }

        try
        {
            modArchiveHandle = await downloadTask.ConfigureAwait(false);
        }
        finally
        {
            if (downloadUri is not null)
                // In case the task was cancelled or faulted
                _downloadHandles.TryRemove(downloadUri, out _);
        }


        return modArchiveHandle.FullName;
    }


    private async Task<ApiModFilesInfo?> GetModFilesInfoAsync(
        IApiGameBananaClient apiClient, GbModId modId,
        bool ignoreCache = false, CancellationToken ct = default)
    {
        if (!ignoreCache)
        {
            var cachedModFilesInfo = _cache.Get<ApiModFilesInfo>(modId);
            if (cachedModFilesInfo != null)
                return cachedModFilesInfo;
        }


        var modFilesInfo = await apiClient.GetModFilesInfoAsync(modId, ct)
            .ConfigureAwait(false);

        if (modFilesInfo == null)
            return null;

        _cache.Set(modId, modFilesInfo);
        return modFilesInfo;
    }
}

public sealed class DownloadHandle()
{
    public required Uri DownloadUri { get; init; }
    public required Task<ModArchiveHandle> DownloadTask { get; init; }
}
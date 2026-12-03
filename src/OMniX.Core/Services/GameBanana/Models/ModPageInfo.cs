using OMniX.Core.Services.GameBanana.ApiModels;

namespace OMniX.Core.Services.GameBanana.Models;

public class ModPageInfo
{
    public ModPageInfo(ApiModProfile apiModProfile)
    {
        ModId = apiModProfile.ModId.ToString();
        ModPageUrl = Uri.TryCreate(apiModProfile.ModPageUrl, UriKind.Absolute, out var modPageUrl) ? modPageUrl : null;
        ModName = apiModProfile.ModName;
        AuthorName = apiModProfile.Author?.AuthorName;
        CategoryName = apiModProfile.Category?.Name;
        SuperCategoryName = apiModProfile.SuperCategory?.Name;

        // 二开：详情统计（ProfilePage 三项都有）
        LikeCount = apiModProfile.LikeCount;
        ViewCount = apiModProfile.ViewCount;
        DownloadCount = apiModProfile.DownloadCount;

        List<Uri> previewImageUrls = [];
        List<Uri> previewThumbs = [];
        List<Uri> previewMedium = [];
        if (apiModProfile.PreviewMedia is not null)
        {
            foreach (var image in apiModProfile.PreviewMedia.Images)
            {
                // 预览媒体里可能夹视频 / 音频条目，只收能解码的图片
                if (image.Type is { } mediaType &&
                    (mediaType.Contains("video", StringComparison.OrdinalIgnoreCase) ||
                     mediaType.Contains("audio", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var basePart = image.BaseUrl?.TrimEnd('/');
                if (string.IsNullOrEmpty(basePart) || string.IsNullOrEmpty(image.ImageId))
                {
                    continue;
                }

                if (!Uri.TryCreate($"{basePart}/{image.ImageId}", UriKind.Absolute, out var original) ||
                    original.Scheme != Uri.UriSchemeHttps ||
                    !original.Host.Equals("images.gamebanana.com", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // 二开修复：GameBanana 实测常常只给第一张截图生成 220/530 变体，
                // 其余截图只有 _sFile100（甚至只有原图）。以前缺变体就整张跳过，
                // 画廊于是只剩 1 张；现在按 220 → 100 → 原图 / 530 → 原图回退，
                // 三个列表严格一一对应，所有截图都能进画廊。
                previewImageUrls.Add(original);
                previewThumbs.Add(BuildVariant(basePart, image.File220)
                                  ?? BuildVariant(basePart, image.File100)
                                  ?? original);
                previewMedium.Add(BuildVariant(basePart, image.File530) ?? original);
            }
        }

        PreviewImages = previewImageUrls.AsReadOnly();
        PreviewThumbs = previewThumbs.AsReadOnly();
        PreviewMedium = previewMedium.AsReadOnly();

        Files = apiModProfile.Files?.Select(apiModFileInfo => new ModFileInfo(apiModFileInfo, ModId)).ToList() ??
                [];
    }

    /// <summary>拼预览图变体 URL；文件名缺失或地址不合法就返回 null 让调用方回退。</summary>
    private static Uri? BuildVariant(string basePart, string? file) =>
        !string.IsNullOrWhiteSpace(file) &&
        Uri.TryCreate($"{basePart}/{file}", UriKind.Absolute, out var uri)
            ? uri
            : null;

    public string ModId { get; init; }
    public Uri? ModPageUrl { get; init; }
    public string? ModName { get; init; }
    public string? AuthorName { get; init; }

    /// <summary>mod 所属子分类名（Skins 下就是角色英文名，如 Suoming）。</summary>
    public string? CategoryName { get; init; }

    /// <summary>mod 所属根分类名（Skins / UI 等）。</summary>
    public string? SuperCategoryName { get; init; }

    public IReadOnlyList<Uri> PreviewImages { get; init; }

    /// <summary>二开：画廊缩略条用（220 宽变体，与 PreviewImages 一一对应，缺失项回退原图）。</summary>
    public IReadOnlyList<Uri> PreviewThumbs { get; init; } = [];

    /// <summary>二开：画廊主图用（530 宽变体，加载比原图快得多）。</summary>
    public IReadOnlyList<Uri> PreviewMedium { get; init; } = [];

    /// <summary>二开：详情统计（ProfilePage 有；列表端点没有下载量）。</summary>
    public int? LikeCount { get; }
    public int? ViewCount { get; }
    public int? DownloadCount { get; }

    public string LikeCountText => LikeCount?.ToString("N0") ?? "–";
    public string ViewCountText => ViewCount?.ToString("N0") ?? "–";
    public string DownloadCountText => DownloadCount?.ToString("N0") ?? "–";

    public IReadOnlyList<ModFileInfo> Files { get; init; }
}
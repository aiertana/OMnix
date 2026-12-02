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
            foreach (var previewMediaImage in apiModProfile.PreviewMedia.Images)
            {
                var imageUrl = Uri.TryCreate(previewMediaImage.BaseUrl + "/" + previewMediaImage.ImageId,
                    UriKind.Absolute, out var uri)
                    ? uri
                    : null;


                if (imageUrl is null ||
                    imageUrl.Scheme != Uri.UriSchemeHttps ||
                    !imageUrl.Host.Equals("images.gamebanana.com", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                previewImageUrls.Add(imageUrl);

                // 二开：画廊变体 —— 缩略条用 220 宽、主图用 530 宽（原图动辄几 MB，
                // 一页几十张会把画廊拖死）；变体缺失就回退原图。
                if (!string.IsNullOrEmpty(previewMediaImage.BaseUrl))
                {
                    var basePart = previewMediaImage.BaseUrl.TrimEnd('/');
                    if (Uri.TryCreate($"{basePart}/{previewMediaImage.File220}", UriKind.Absolute, out var t))
                    {
                        previewThumbs.Add(t);
                    }

                    if (Uri.TryCreate($"{basePart}/{previewMediaImage.File530}", UriKind.Absolute, out var m))
                    {
                        previewMedium.Add(m);
                    }
                }
            }
        }

        PreviewImages = previewImageUrls.AsReadOnly();
        PreviewThumbs = previewThumbs.AsReadOnly();
        PreviewMedium = previewMedium.AsReadOnly();

        Files = apiModProfile.Files?.Select(apiModFileInfo => new ModFileInfo(apiModFileInfo, ModId)).ToList() ??
                [];
    }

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
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using MikoMiko.Models;

namespace MikoMiko.Services;

/// <summary>网页正文抽取结果：标题 + 正文段落 / 图片，供软件内帖子阅读器样式渲染。</summary>
public sealed class WebArticle
{
    public string Title { get; init; } = string.Empty;
    public string Summary { get; init; } = string.Empty;
    public string Cover { get; set; } = string.Empty;
    public string SourceUrl { get; init; } = string.Empty;
    public string SiteName { get; init; } = string.Empty;
    public List<PostBlock> Blocks { get; } = new();
    public List<string> Images { get; } = new();
}

/// <summary>
/// 1.0.80：把启动页「相关内容」里的官方活动 / 公告 / 资讯网页抽成阅读视图用的标题与图文块。
/// 只做轻量正则抽取（不引第三方 DOM 解析），抽不到足够正文时返回 null，由调用方降级到软件内 WebView。
/// </summary>
public static class WebArticleService
{
    private static readonly HttpClient Http = CreateClient();

    private static readonly Regex MetaTag = new(@"<meta\b[^>]*>", RegexOptions.IgnoreCase);
    private static readonly Regex TitleTag = new(@"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex H1Tag = new(@"<h1[^>]*>(.*?)</h1>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex NoiseBlock = new(
        @"<(script|style|noscript|svg|iframe|head)\b[^>]*>.*?</\1>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex CommentBlock = new(@"<!--.*?-->", RegexOptions.Singleline);
    private static readonly Regex ImgTag = new(@"<img\b[^>]*>", RegexOptions.IgnoreCase);
    private static readonly Regex BreakTag = new(@"<br\s*/?>", RegexOptions.IgnoreCase);
    private static readonly Regex BlockTag = new(@"</(p|div|li|h1|h2|h3|h4|section|article|tr|blockquote)>",
        RegexOptions.IgnoreCase);
    private static readonly Regex Tag = new(@"<[^>]+>", RegexOptions.Singleline);
    private static readonly Regex Spaces = new(@"[ \t\u00A0]+");
    private static readonly Regex ManyNewlines = new(@"\n{2,}");

    // 页头页脚 / 导航 / 登录等噪音文案，抽正文时直接丢掉。
    private static readonly string[] NoiseWords =
    {
        "版权所有", "ICP备", "ICP证", "网络文化经营许可证", "增值电信业务", "举报电话", "未成年人",
        "公司地址", "客服热线", "隐私政策", "用户协议", "关于我们", "加入我们", "商务合作",
        "扫码下载", "下载米游社", "打开米游社", "立即下载", "切换语言", "分享到", "上一页", "下一页",
    };

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
        })
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) " +
            "Chrome/120.0.0.0 Safari/537.36 MikoMiko/1.0.80");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        return client;
    }

    /// <summary>拉取并抽取网页正文；正文过少（多为 SPA 活动页）时返回 null。</summary>
    public static async Task<WebArticle?> LoadAsync(string url, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;

        string html;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Referrer = new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var response = await Http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            html = DecodeHtml(bytes, response.Content.Headers.ContentType?.CharSet);
        }
        catch
        {
            return null;
        }

        return Extract(html, uri);
    }

    private static WebArticle Extract(string html, Uri uri)
    {
        var title = ReadMeta(html, "og:title") ?? Clean(TitleTag.Match(html).Groups[1].Value);
        var description = ReadMeta(html, "og:description") ?? ReadMeta(html, "description") ?? string.Empty;
        var cover = ReadMeta(html, "og:image") ?? ReadMeta(html, "twitter:image") ?? string.Empty;

        if (string.IsNullOrWhiteSpace(title))
        {
            var h1 = H1Tag.Match(html);
            if (h1.Success) title = Clean(h1.Groups[1].Value);
        }
        title = StripSiteSuffix(title);

        var body = html;
        body = CommentBlock.Replace(body, " ");
        body = NoiseBlock.Replace(body, " ");
        body = BreakTag.Replace(body, "\n");
        body = BlockTag.Replace(body, "\n");

        var article = new WebArticle
        {
            Title = WebUtility.HtmlDecode(title).Trim(),
            Summary = WebUtility.HtmlDecode(description).Trim(),
            Cover = Absolute(cover, uri),
            SourceUrl = uri.ToString(),
            SiteName = uri.Host,
        };

        // 按出现顺序把图片标签换成占位符，再抽纯文本段落，最后按顺序还原。
        var images = new List<string>();
        var tokens = new Dictionary<string, int>();
        var withTokens = ImgTag.Replace(body, match =>
        {
            var src = Attr(match.Value, "data-src") ?? Attr(match.Value, "data-original") ?? Attr(match.Value, "src");
            if (string.IsNullOrWhiteSpace(src)) return " ";
            if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return " ";
            var absolute = Absolute(src, uri);
            if (absolute.Length == 0) return " ";
            if (IsDecor(absolute)) return " ";
            var token = $"\u0001{images.Count}\u0001";
            images.Add(absolute);
            tokens[token] = images.Count - 1;
            return "\n" + token + "\n";
        });

        var text = Tag.Replace(withTokens, "\n");
        text = WebUtility.HtmlDecode(text);
        text = Spaces.Replace(text, " ");
        text = text.Replace("\r", string.Empty);
        text = ManyNewlines.Replace(text, "\n\n");

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            // 图片占位符
            if (line.Length >= 3 && line[0] == '\u0001' && line[^1] == '\u0001')
            {
                var inner = line.Trim('\u0001');
                if (int.TryParse(inner, out var index) && index >= 0 && index < images.Count &&
                    article.Images.Count < 30)
                {
                    article.Images.Add(images[index]);
                    article.Blocks.Add(new PostBlock { Kind = "image", Url = images[index] });
                }
                continue;
            }

            if (line.Length < 4) continue;
            if (NoiseWords.Any(word => line.Contains(word, StringComparison.Ordinal))) continue;
            if (article.Blocks.Count(b => b.IsText) >= 80) break;
            article.Blocks.Add(new PostBlock { Kind = "text", Text = line });
        }

        if (article.Cover.Length == 0 && article.Images.Count > 0) article.Cover = article.Images[0];

        // 正文太少：基本可以断定是 JS 渲染的 SPA 活动页，交给 WebView 兜底。
        var textLength = article.Blocks.Where(b => b.IsText).Sum(b => b.Text.Length);
        if (textLength < 60) return null;
        return article;
    }

    private static bool IsDecor(string url)
    {
        var lower = url.ToLowerInvariant();
        return lower.Contains("/icon") || lower.Contains("logo") || lower.Contains("avatar") ||
               lower.Contains("favicon") || lower.Contains("sprite") || lower.EndsWith(".svg");
    }

    private static string? ReadMeta(string html, string property)
    {
        foreach (Match meta in MetaTag.Matches(html))
        {
            var tag = meta.Value;
            var key = Attr(tag, "property") ?? Attr(tag, "name");
            if (key is null || !key.Equals(property, StringComparison.OrdinalIgnoreCase)) continue;
            var content = Attr(tag, "content");
            if (!string.IsNullOrWhiteSpace(content)) return WebUtility.HtmlDecode(content).Trim();
        }
        return null;
    }

    private static string? Attr(string tag, string name)
    {
        var match = Regex.Match(tag,
            $@"\b{Regex.Escape(name)}\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^\s>]+))",
            RegexOptions.IgnoreCase);
        return match.Success ? match.Groups["v"].Value : null;
    }

    private static string Absolute(string url, Uri baseUri)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;
        url = url.Trim();
        if (url.StartsWith("//", StringComparison.Ordinal)) return "https:" + url;
        if (Uri.TryCreate(url, UriKind.Absolute, out var absolute)) return absolute.ToString();
        return Uri.TryCreate(baseUri, url, out var combined) ? combined.ToString() : string.Empty;
    }

    private static string StripSiteSuffix(string title)
    {
        var value = title.Trim();
        foreach (var separator in new[] { " - ", " — ", "_", "|" })
        {
            var index = value.LastIndexOf(separator, StringComparison.Ordinal);
            if (index > 6 && value.Length - index <= 18) value = value[..index].Trim();
        }
        return value;
    }

    private static string Clean(string html)
    {
        var text = Tag.Replace(html, " ");
        return Spaces.Replace(WebUtility.HtmlDecode(text), " ").Trim();
    }

    private static string DecodeHtml(byte[] bytes, string? charset)
    {
        try
        {
            var name = string.IsNullOrWhiteSpace(charset) ? "utf-8" : charset.Trim('"', '\'', ' ');
            if (name.Equals("gbk", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("gb2312", StringComparison.OrdinalIgnoreCase))
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(name).GetString(bytes);
        }
        catch
        {
            return Encoding.UTF8.GetString(bytes);
        }
    }
}
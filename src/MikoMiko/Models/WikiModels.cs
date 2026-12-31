namespace MikoMiko.Models;

/// <summary>百科（WIKI）频道，用于详情页下划的百科区页签。</summary>
public sealed class WikiChannel
{
    public WikiChannel(string id, string name, string icon = "")
    {
        Id = id;
        Name = name;
        Icon = icon;
    }

    public string Id { get; }

    public string Name { get; }

    /// <summary>频道图标：官方频道树 ch_ext 里的 icon_url，部分频道官方没配。</summary>
    public string Icon { get; }

    public bool HasIcon => !string.IsNullOrWhiteSpace(Icon);

    public override string ToString() => Name;
}

/// <summary>百科词条列表项。</summary>
public sealed class WikiEntry
{
    public string Id { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Icon { get; set; } = string.Empty;

    public string Summary { get; set; } = string.Empty;

    public bool HasIcon => !string.IsNullOrWhiteSpace(Icon);
}

/// <summary>
/// 词条正文的一段：标题 / 文本 / 键值 / 图片。全部来自官方百科接口原字段，不做改写。
/// </summary>
public sealed class WikiBlock
{
    public string Kind { get; set; } = "text";

    public string Text { get; set; } = string.Empty;

    public string Value { get; set; } = string.Empty;

    public string ImageUrl { get; set; } = string.Empty;

    public bool IsTitle => Kind == "title";

    public bool IsImage => Kind == "image" && !string.IsNullOrWhiteSpace(ImageUrl);

    public bool IsKeyValue => Kind == "kv";

    public bool IsPlainText => Kind == "text";
}

namespace MuseLauncher.Core;

/// <summary>
/// 账号元数据。登录数据由每账号独立的 WebView2 用户数据目录负责持久化。
/// </summary>
public class Account
{
    public Account(long id, string name)
    {
        Id = id;
        Name = name;
    }

    public long Id { get; }
    public string Name { get; set; } = "";

    /// <summary>头像：1-2 个字符或 emoji，默认 "m"</summary>
    public string Avatar { get; set; } = "m";

    /// <summary>自定义图片头像（可为应用数据 avatars 目录文件名，或本地图片完整路径；空表示使用文字头像）</summary>
    public string AvatarImage { get; set; } = "";

    /// <summary>自定义聊天背景图（应用数据 backgrounds 目录文件名，或本地图片完整路径；空表示默认背景，按账号单独设置）</summary>
    public string BackgroundImage { get; set; } = "";

    /// <summary>
    /// 旧版单代理地址（兼容保留）。双地址字段都为空时，解析时代理按 host 归类回落到此值；
    /// 保存双地址配置时此字段同步为镜像值（家里优先），供旧版本与凭证归档读取。
    /// </summary>
    public string Proxy { get; set; } = "";

    /// <summary>家里代理地址（双地址），空 = 未配置</summary>
    public string ProxyHome { get; set; } = "";

    /// <summary>外面代理地址（双地址），空 = 未配置</summary>
    public string ProxyOutside { get; set; } = "";

    /// <summary>双地址选择模式，默认 Auto（家里优先、探测不通自动回落外面）</summary>
    public ProxyMode ProxyMode { get; set; } = ProxyMode.Auto;

    /// <summary>取消浏览器的本机地址代理绕过；不是系统级防直连。</summary>
    public bool ForceProxy { get; set; }

    /// <summary>标签（侧栏可按标签搜索）</summary>
    public List<string> Tags { get; set; } = new();

    /// <summary>
    /// NAS 同步身份（不透明字符串，跨端合并的键）。空 = 尚未分配，
    /// 首次启用同步时由同步层生成并回存；从远端导入的账号保留远端 id。
    /// </summary>
    public string SyncId { get; set; } = "";

    /// <summary>账号字段最后修改时间（Unix 毫秒，同步合并按此取新）；旧数据缺省 0。</summary>
    public long UpdatedAt { get; set; }

    /// <summary>CK 最后变更时间（Unix 毫秒，同步合并时 CK 独立按此取新）；旧数据缺省 0。</summary>
    public long CkUpdatedAt { get; set; }

    /// <summary>登录态：运行时从 Cookie 探测，不持久化</summary>
    public bool Logged { get; set; }

    public Account Clone() => new(Id, Name)
    {
        Avatar = Avatar,
        AvatarImage = AvatarImage,
        BackgroundImage = BackgroundImage,
        Proxy = Proxy,
        ProxyHome = ProxyHome,
        ProxyOutside = ProxyOutside,
        ProxyMode = ProxyMode,
        ForceProxy = ForceProxy,
        Tags = new List<string>(Tags),
        SyncId = SyncId,
        UpdatedAt = UpdatedAt,
        CkUpdatedAt = CkUpdatedAt,
        Logged = Logged,
    };
}

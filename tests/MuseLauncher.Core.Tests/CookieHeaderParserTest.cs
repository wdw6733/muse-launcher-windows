using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

public sealed class CookieHeaderParserTest
{
    [Fact]
    public void HeaderString_ParsesPairsAndForcesAuthFlags()
    {
        var cookies = CookieHeaderParser.Parse("hatch_sess=abc=def; theme=dark; quoted=\"a b\"");

        Assert.Equal(3, cookies.Count);
        var auth = cookies.Single(c => c.Name == CookieHeaderParser.AuthCookieName);
        Assert.Equal("abc=def", auth.Value);
        Assert.Equal(".muse.ai", auth.Domain);
        Assert.Equal("/", auth.Path);
        Assert.True(auth.IsSecure);
        Assert.True(auth.IsHttpOnly);
        Assert.True(auth.IsSession);
        Assert.Null(auth.ExpiresUnixSeconds);
        Assert.Equal("Lax", auth.SameSite);
        // 普通 Cookie 不被强行改标志，引号包裹的值去掉引号。
        var theme = cookies.Single(c => c.Name == "theme");
        Assert.False(theme.IsSecure);
        Assert.False(theme.IsHttpOnly);
        Assert.Equal("a b", cookies.Single(c => c.Name == "quoted").Value);
    }

    [Fact]
    public void HeaderString_StripsCookiePrefixAndSkipsJunkSegments()
    {
        var cookies = CookieHeaderParser.Parse("Cookie: hatch_sess=xyz; ; noequals; =orphan");

        var auth = Assert.Single(cookies);
        Assert.Equal("xyz", auth.Value);
    }

    [Fact]
    public void HeaderString_MissingAuth_ThrowsWithoutValue()
    {
        var ex = Assert.Throws<FormatException>(() => CookieHeaderParser.Parse("theme=darksecret"));

        Assert.Contains("hatch_sess", ex.Message);
        Assert.DoesNotContain("darksecret", ex.Message);
    }

    [Fact]
    public void Empty_Throws()
    {
        Assert.Throws<FormatException>(() => CookieHeaderParser.Parse(""));
        Assert.Throws<FormatException>(() => CookieHeaderParser.Parse("   "));
        Assert.Throws<FormatException>(() => CookieHeaderParser.Parse(null));
    }

    [Fact]
    public void JsonObject_ParsesStringMap()
    {
        var cookies = CookieHeaderParser.Parse("{\"hatch_sess\":\"tok123\",\"locale\":\"zh-CN\"}");

        Assert.Equal(2, cookies.Count);
        var auth = cookies.Single(c => c.Name == "hatch_sess");
        Assert.Equal("tok123", auth.Value);
        Assert.True(auth.IsSecure);
        Assert.True(auth.IsHttpOnly);
        Assert.True(auth.IsSession);
    }

    [Fact]
    public void JsonArray_ParsesCookieEditorShape()
    {
        const string json = """
        [
          {"name":"hatch_sess","value":"tok","domain":".muse.ai","path":"/","expirationDate":1893456000,"httpOnly":false,"secure":false,"sameSite":"lax","session":false},
          {"name":"pref","value":"1","domain":"muse.ai","path":"/","httpOnly":true,"secure":true,"sameSite":"no_restriction"},
          {"name":"tracker","value":"x","domain":".example.com","path":"/"}
        ]
        """;

        var cookies = CookieHeaderParser.Parse(json);

        // 非 muse.ai 域名的条目被跳过。
        Assert.Equal(2, cookies.Count);
        var auth = cookies.Single(c => c.Name == "hatch_sess");
        // 源数据写了 false，hatch_sess 仍强制 Secure + HttpOnly。
        Assert.True(auth.IsSecure);
        Assert.True(auth.IsHttpOnly);
        Assert.False(auth.IsSession);
        Assert.Equal(1893456000d, auth.ExpiresUnixSeconds);
        var pref = cookies.Single(c => c.Name == "pref");
        Assert.Equal("None", pref.SameSite);
        Assert.True(pref.IsSession);
        Assert.True(pref.IsHttpOnly);
    }

    [Fact]
    public void JsonArray_SessionFlagIgnoresExpiry()
    {
        const string json = """
        [{"name":"hatch_sess","value":"tok","expirationDate":1893456000,"session":true}]
        """;

        var auth = Assert.Single(CookieHeaderParser.Parse(json));
        Assert.True(auth.IsSession);
        Assert.Null(auth.ExpiresUnixSeconds);
        Assert.Equal(".muse.ai", auth.Domain);
    }

    [Fact]
    public void InvalidJson_Throws()
    {
        Assert.Throws<FormatException>(() => CookieHeaderParser.Parse("{not json"));
        Assert.Throws<FormatException>(() => CookieHeaderParser.Parse("[{\"name\":"));
    }

    [Fact]
    public void Duplicates_LastValueWins()
    {
        var cookies = CookieHeaderParser.Parse("hatch_sess=old; hatch_sess=new");

        var auth = Assert.Single(cookies);
        Assert.Equal("new", auth.Value);
    }

    [Fact]
    public void ParsedOutput_PassesArchiveValidation()
    {
        var cookies = CookieHeaderParser.Parse(
            "[{\"name\":\"hatch_sess\",\"value\":\"tok\",\"domain\":\".muse.ai\",\"path\":\"/\",\"expirationDate\":1893456000,\"sameSite\":\"strict\"}]");

        // 与写入通道（PendingCredentials / RestoreMuseCookiesAsync）使用同一套校验规则。
        CredentialArchive.Validate(new CredentialBundle
        {
            Accounts = new() { new CredentialAccount { CookiesCaptured = true, Cookies = cookies } },
        });
    }
}

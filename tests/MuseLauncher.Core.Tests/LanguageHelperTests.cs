using System.Text.RegularExpressions;
using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

public sealed class LanguageHelperTests
{
    private sealed class MemoryKvStore : IKeyValueStore
    {
        private readonly Dictionary<string, object?> data = new();
        public string? GetString(string key, string? defaultValue) => data.TryGetValue(key, out var v) && v is string s ? s : defaultValue;
        public long GetLong(string key, long defaultValue) => data.TryGetValue(key, out var v) && v is long l ? l : defaultValue;
        public bool GetBoolean(string key, bool defaultValue) => data.TryGetValue(key, out var v) && v is bool b ? b : defaultValue;
        public void PutString(string key, string? value) => data[key] = value;
        public void PutLong(string key, long value) => data[key] = value;
        public void PutBoolean(string key, bool value) => data[key] = value;
        public void PutAll(IReadOnlyDictionary<string, object?> values)
        {
            foreach (var kv in values) data[kv.Key] = kv.Value;
        }
    }

    [Theory]
    [InlineData(null, LanguageHelper.System)]
    [InlineData("", LanguageHelper.System)]
    [InlineData("   ", LanguageHelper.System)]
    [InlineData("system", LanguageHelper.System)]
    [InlineData("AUTO", LanguageHelper.System)]
    [InlineData("fr-FR", LanguageHelper.System)]
    [InlineData("zh", LanguageHelper.Zh)]
    [InlineData("zh-CN", LanguageHelper.Zh)]
    [InlineData("zh_CN", LanguageHelper.Zh)]
    [InlineData("ZH-Hans", LanguageHelper.Zh)]
    [InlineData("en", LanguageHelper.En)]
    [InlineData("en-US", LanguageHelper.En)]
    [InlineData("en_GB", LanguageHelper.En)]
    public void Normalize_MapsVariantsAndFallbacks(string? input, string expected)
    {
        Assert.Equal(expected, LanguageHelper.Normalize(input));
    }

    [Theory]
    [InlineData("zh", "en-US", LanguageHelper.Zh)]
    [InlineData("en", "zh-CN", LanguageHelper.En)]
    [InlineData("system", "zh-CN", LanguageHelper.Zh)]
    [InlineData("system", "zh-TW", LanguageHelper.Zh)]
    [InlineData("system", "en-US", LanguageHelper.En)]
    [InlineData("system", "ja-JP", LanguageHelper.En)]
    [InlineData("system", "", LanguageHelper.En)]
    public void ResolveEffective_FollowsSystemOrExplicitPreference(string pref, string sys, string expected)
    {
        Assert.Equal(expected, LanguageHelper.ResolveEffective(pref, sys));
    }

    [Theory]
    [InlineData("zh", "en-US", "zh-CN")]
    [InlineData("en", "zh-CN", "en-US")]
    [InlineData("system", "zh-CN", "zh-CN")]
    [InlineData("system", "en-US", "en-US")]
    [InlineData("system", "ja-JP", "en-US")]
    public void ToBrowserLocaleTag_MapsToBcp47Locale(string pref, string sys, string expected)
    {
        Assert.Equal(expected, LanguageHelper.ToBrowserLocaleTag(pref, sys));
    }

    [Fact]
    public void AccountsStore_PersistsLanguagePreference()
    {
        var store = new AccountsStore(new MemoryKvStore());
        Assert.Equal(LanguageHelper.System, store.GetLanguage());

        store.SetLanguage("en-US");
        Assert.Equal(LanguageHelper.En, store.GetLanguage());

        store.SetLanguage("zh_CN");
        Assert.Equal(LanguageHelper.Zh, store.GetLanguage());

        store.SetLanguage("invalid");
        Assert.Equal(LanguageHelper.System, store.GetLanguage());
    }

    [Fact]
    public void StringsCs_ZhAndEnTablesHaveMatchingKeys()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "MuseLauncher.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        var stringsPath = Path.Combine(dir!.FullName, "src", "MuseLauncher", "Strings.cs");
        var source = File.ReadAllText(stringsPath);

        var zhStart = source.IndexOf("Zh = new Dictionary<string, string>", StringComparison.Ordinal);
        var enStart = source.IndexOf("En = new Dictionary<string, string>", StringComparison.Ordinal);
        Assert.True(zhStart > 0 && enStart > zhStart);

        var zhBlock = source[zhStart..enStart];
        var enBlock = source[enStart..];

        var keyRegex = new Regex(@"\[nameof\((\w+)\)\]\s*=", RegexOptions.Compiled);
        var zhKeys = keyRegex.Matches(zhBlock).Select(m => m.Groups[1].Value).OrderBy(x => x).ToList();
        var enKeys = keyRegex.Matches(enBlock).Select(m => m.Groups[1].Value).OrderBy(x => x).ToList();

        Assert.NotEmpty(zhKeys);
        Assert.Equal(zhKeys, enKeys);
    }
}

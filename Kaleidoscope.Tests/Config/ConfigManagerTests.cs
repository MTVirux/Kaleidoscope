using Kaleidoscope.Config;
using Xunit;

namespace Kaleidoscope.Tests.Config;

/// <summary>
/// ConfigManager loads layouts.json; a bad load used to replace every layout with an empty list.
/// These pin the recovery rules: keep a .bak on save, move a damaged file aside (never delete it),
/// recover from the backup, and only fall back to defaults when nothing readable is left.
/// </summary>
public sealed class ConfigManagerTests : IDisposable
{
    private sealed class Sample
    {
        public string Name { get; set; } = "default";
        public int Count { get; set; }
        public List<string> Tags { get; set; } = new();
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kaleidoscope-config-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private string PathOf(string name) => Path.Combine(_dir, name);

    private string[] DamagedCopies(string name) => Directory.GetFiles(_dir, name + ".corrupt-*");

    private static T Fail<T>() => throw new InvalidOperationException("factory must not run");

    [Fact]
    public void Constructor_CreatesMissingFolder()
    {
        Assert.False(Directory.Exists(_dir));
        _ = new ConfigManager(_dir);
        Assert.True(Directory.Exists(_dir));
    }

    [Fact]
    public void Constructor_NullFolder_Throws()
        => Assert.Throws<ArgumentNullException>(() => new ConfigManager(null!));

    [Fact]
    public void LoadOrCreate_MissingFile_ReturnsDefaultAndSavesIt()
    {
        var manager = new ConfigManager(_dir);

        var loaded = manager.LoadOrCreate("sample.json", () => new Sample { Name = "fresh", Count = 1 });

        Assert.Equal("fresh", loaded.Name);
        Assert.Contains("\"fresh\"", File.ReadAllText(PathOf("sample.json")));
        Assert.Empty(DamagedCopies("sample.json"));
    }

    [Fact]
    public void LoadOrCreate_ValidFile_LoadsItWithoutCallingTheFactory()
    {
        var manager = new ConfigManager(_dir);
        File.WriteAllText(PathOf("sample.json"), "{ \"Name\": \"saved\", \"Count\": 7, \"Tags\": [\"a\", \"b\"] }");

        var loaded = manager.LoadOrCreate("sample.json", Fail<Sample>);

        Assert.Equal("saved", loaded.Name);
        Assert.Equal(7, loaded.Count);
        Assert.Equal(new[] { "a", "b" }, loaded.Tags);
    }

    [Fact]
    public void LoadOrCreate_UnknownAndMissingProperties_AreTolerated()
    {
        // Files written by older/newer plugin versions must still load.
        var manager = new ConfigManager(_dir);
        File.WriteAllText(PathOf("sample.json"), "{ \"Name\": \"old\", \"RemovedSetting\": true }");

        var loaded = manager.LoadOrCreate("sample.json", Fail<Sample>);

        Assert.Equal("old", loaded.Name);
        Assert.Equal(0, loaded.Count);
        Assert.Empty(loaded.Tags);
    }

    [Fact]
    public void LoadOrCreate_ListFile_RoundTrips()
    {
        // layouts.json is stored as a bare JSON array.
        var manager = new ConfigManager(_dir);
        manager.Save("layouts.json", new List<Sample> { new() { Name = "Main" }, new() { Name = "Crafting", Count = 3 } });

        var loaded = manager.LoadOrCreate("layouts.json", Fail<List<Sample>>);

        Assert.Equal(new[] { "Main", "Crafting" }, loaded.Select(s => s.Name));
        Assert.Equal(3, loaded[1].Count);
    }

    [Fact]
    public void Save_KeepsThePreviousVersionAsBackup()
    {
        var manager = new ConfigManager(_dir);
        manager.Save("sample.json", new Sample { Name = "first" });
        Assert.False(File.Exists(PathOf("sample.json.bak")));     // nothing to back up yet

        manager.Save("sample.json", new Sample { Name = "second" });

        Assert.Contains("second", File.ReadAllText(PathOf("sample.json")));
        Assert.Contains("first", File.ReadAllText(PathOf("sample.json.bak")));
        Assert.False(File.Exists(PathOf("sample.json.tmp")));
    }

    [Fact]
    public void LoadOrCreate_DamagedFileWithBackup_RecoversTheBackupAndKeepsTheDamagedFile()
    {
        var manager = new ConfigManager(_dir);
        manager.Save("layouts.json", new List<Sample> { new() { Name = "Older layout" } });
        manager.Save("layouts.json", new List<Sample> { new() { Name = "Latest layout" } });
        const string broken = "[ { \"Name\": \"Half-written lay";
        File.WriteAllText(PathOf("layouts.json"), broken);

        var loaded = manager.LoadOrCreate("layouts.json", Fail<List<Sample>>);

        Assert.Equal("Older layout", Assert.Single(loaded).Name);
        Assert.Contains("Older layout", File.ReadAllText(PathOf("layouts.json")));
        Assert.Equal(broken, File.ReadAllText(Assert.Single(DamagedCopies("layouts.json"))));
    }

    [Fact]
    public void LoadOrCreate_DamagedFileWithoutBackup_UsesDefaultAndKeepsTheDamagedFile()
    {
        var manager = new ConfigManager(_dir);
        const string broken = "{ \"not\": \"a list\" }";
        File.WriteAllText(PathOf("layouts.json"), broken);

        var loaded = manager.LoadOrCreate("layouts.json", () => new List<Sample> { new() { Name = "seed" } });

        Assert.Equal("seed", Assert.Single(loaded).Name);
        Assert.Contains("seed", File.ReadAllText(PathOf("layouts.json")));
        Assert.Equal(broken, File.ReadAllText(Assert.Single(DamagedCopies("layouts.json"))));
    }

    [Fact]
    public void LoadOrCreate_RepeatedDamage_NeverOverwritesAnEarlierDamagedCopy()
    {
        var manager = new ConfigManager(_dir);

        File.WriteAllText(PathOf("sample.json"), "{ broken one");
        manager.LoadOrCreate("sample.json", () => new Sample());
        File.WriteAllText(PathOf("sample.json"), "{ broken two");
        manager.LoadOrCreate("sample.json", () => new Sample());

        var copies = DamagedCopies("sample.json").Select(p => File.ReadAllText(p)).OrderBy(t => t).ToList();
        Assert.Equal(new[] { "{ broken one", "{ broken two" }, copies);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("null")]
    public void LoadOrCreate_EmptyOrNullFile_FallsBackToTheBackup(string content)
    {
        var manager = new ConfigManager(_dir);
        manager.Save("sample.json", new Sample { Name = "from backup" });
        manager.Save("sample.json", new Sample { Name = "current" });
        File.WriteAllText(PathOf("sample.json"), content);

        var loaded = manager.LoadOrCreate("sample.json", Fail<Sample>);

        Assert.Equal("from backup", loaded.Name);
    }

    [Fact]
    public void LoadOrCreate_MissingFileWithBackup_RestoresTheBackup()
    {
        var manager = new ConfigManager(_dir);
        manager.Save("sample.json", new Sample { Name = "kept" });
        manager.Save("sample.json", new Sample { Name = "lost" });
        File.Delete(PathOf("sample.json"));

        var loaded = manager.LoadOrCreate("sample.json", Fail<Sample>);

        Assert.Equal("kept", loaded.Name);
        Assert.Contains("kept", File.ReadAllText(PathOf("sample.json")));
    }

    [Fact]
    public void LoadOrCreate_DamagedFileAndDamagedBackup_UsesDefault()
    {
        var manager = new ConfigManager(_dir);
        File.WriteAllText(PathOf("sample.json"), "{ broken");
        File.WriteAllText(PathOf("sample.json.bak"), "also { broken");

        var loaded = manager.LoadOrCreate("sample.json", () => new Sample { Name = "default used" });

        Assert.Equal("default used", loaded.Name);
        Assert.Single(DamagedCopies("sample.json"));
    }

    [Fact]
    public void Save_ThenLoad_RoundTrips()
    {
        new ConfigManager(_dir).Save("sample.json", new Sample { Name = "round", Count = 42, Tags = { "x" } });

        var loaded = new ConfigManager(_dir).LoadOrCreate("sample.json", Fail<Sample>);

        Assert.Equal("round", loaded.Name);
        Assert.Equal(42, loaded.Count);
        Assert.Equal(new[] { "x" }, loaded.Tags);
    }

    [Fact]
    public void Save_FailureIsLoggedNotThrown()
    {
        var manager = new ConfigManager(_dir);
        // A directory where the file should go makes the final move fail.
        Directory.CreateDirectory(PathOf("blocked.json"));

        var ex = Record.Exception(() => manager.Save("blocked.json", new Sample()));

        Assert.Null(ex);
        Assert.Contains(Kaleidoscope.Services.LogService.Snapshot(), e => e.Contains("blocked.json"));
    }
}

using System.IO.Compression;
using System.Net;
using System.Text;
using MMUCS.Core;
using Xunit;

namespace MMUCS.Desktop.Tests;

/// <summary>
/// The Mods view's repository (ModRepository): a mods.json listing zips, installed into _mods beside the game
/// without anything landing outside the mod's folder, checked against its SHA-256, and made by mods --pack.
/// </summary>
public class ModRepositoryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mmucs-repo-" + Guid.NewGuid().ToString("N"));
    private string Game => Path.Combine(_dir, "COMI.LA0");
    private string Mods => Path.Combine(_dir, "_mods");

    public ModRepositoryTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        Directory.Delete(_dir, true);
        GC.SuppressFinalize(this);
    }

    private static ZipArchive Zip(params (string Name, string Text)[] files)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, text) in files)
                using (var w = new StreamWriter(zip.CreateEntry(name).Open())) w.Write(text);
        stream.Position = 0;
        return new ZipArchive(stream, ZipArchiveMode.Read);
    }

    [Fact]
    public void A_mods_json_lists_its_mods_with_zips_from_its_own_address_and_leaves_out_ones_that_aren_t_folder_names()
    {
        var index = ModRepository.Parse("""
            { "name": "Ours", "mods": [
              { "id": "Wide", "version": "1.2.0", "zip": "zips/Wide-1.2.0.zip", "sha256": "ABC", "size": 10, "category": "Images" },
              { "id": "../evil", "zip": "x.zip" },
              { "id": "NoZip" } ] }
            """, new Uri("https://someone.github.io/mods/mods.json"));
        Assert.Equal("Ours", index.Name);
        var wide = Assert.Single(index.Mods);
        Assert.Equal(("Wide", "1.2.0", "Images", "abc", 10L), (wide.Id, wide.Version, wide.Category, wide.Sha256, wide.Size));
        Assert.Equal("https://someone.github.io/mods/zips/Wide-1.2.0.zip", wide.Zip.ToString());
    }

    [Fact]
    public void Installing_writes_the_mod_s_folder_from_a_zip_of_it_or_of_its_files_and_an_update_keeps_it_off()
    {
        Directory.CreateDirectory(Mods);
        using (var zip = Zip(("Wide/mod.json", """{ "name": "Wide screen" }"""), ("Wide/rooms/a.png", "png")))
            ModRepository.Install(zip, "Wide", Mods, "1.0.0");
        var mod = Assert.Single(ModRepository.Scan(Game));
        Assert.Equal(("Wide", "Wide screen", "1.0.0", true, "Images"), (mod.Id, mod.Name, mod.Version, mod.Enabled, mod.Category));

        // Switched off, then updated from a zip of just its files: it stays off, and the old files go.
        ModRepository.SetEnabled(mod.Folder, false);
        using (var zip = Zip(("mod.json", """{ "name": "Wide screen", "tracks": {} }""")))
            ModRepository.Install(zip, "Wide", Mods, "1.1.0");
        mod = Assert.Single(ModRepository.Scan(Game));
        Assert.Equal(("1.1.0", false, "Music"), (mod.Version, mod.Enabled, mod.Category));
        Assert.False(File.Exists(Path.Combine(mod.Folder, "rooms", "a.png")));
        Assert.Equal(["Wide"], Directory.GetDirectories(Mods).Select(Path.GetFileName));
    }

    [Fact]
    public void A_zip_with_a_file_that_would_land_outside_the_mod_s_folder_installs_nothing_and_leaves_the_old_one()
    {
        Directory.CreateDirectory(Mods);
        using (var zip = Zip(("mod.json", "{}"))) ModRepository.Install(zip, "Wide", Mods, "1.0.0");
        using (var bad = Zip(("mod.json", "{}"), ("../../escaped.txt", "x")))
            Assert.Throws<InvalidDataException>(() => ModRepository.Install(bad, "Wide", Mods, "2.0.0"));
        Assert.False(File.Exists(Path.Combine(_dir, "escaped.txt")));
        Assert.Equal("1.0.0", Assert.Single(ModRepository.Scan(Game)).Version);
        using (var none = Zip(("readme.txt", "x")))
            Assert.Throws<InvalidDataException>(() => ModRepository.Install(none, "Other", Mods));
        Assert.Throws<InvalidDataException>(() => ModRepository.Install(Zip(("mod.json", "{}")), "..", Mods));
    }

    [Fact]
    public void An_enabled_mod_saying_widescreen_turns_on_the_16_by_9_view_and_shows_as_a_widescreen_mod()
    {
        string wide = Path.Combine(Mods, "Wide");
        Directory.CreateDirectory(Path.Combine(wide, "rooms"));
        Assert.False(GameMods.AnyWidescreen(Game)); // no mods: the 4:3 screen
        File.WriteAllText(Path.Combine(wide, "mod.json"), """{ "enabled": true, "widescreen": true }""");
        Assert.True(GameMods.AnyWidescreen(Game));
        Assert.Equal("Widescreen, Images", Assert.Single(ModRepository.Scan(Game)).Category);
        ModRepository.SetEnabled(wide, false);
        Assert.False(GameMods.AnyWidescreen(Game));
    }

    [Fact]
    public void Switching_on_one_scale_of_a_hi_res_pack_turns_its_other_scales_off_and_leaves_other_mods_alone()
    {
        void Mod(string folder, string json)
        {
            Directory.CreateDirectory(Path.Combine(Mods, folder));
            File.WriteAllText(Path.Combine(Mods, folder, "mod.json"), json);
        }
        Mod("Actors", """{ "scale": 4, "enabled": true }""");
        Mod("Actors_2x", """{ "scale": 2, "enabled": false }""");
        Mod("Rooms", """{ "scale": 4, "enabled": true }""");
        Mod("Rooms_2x", """{ "scale": 2, "enabled": true }""");
        Mod("Wide", """{ "widescreen": true, "enabled": true }""");
        Mod("Wide_2x", """{ "enabled": true }"""); // not hi-res: not a scale of Wide
        bool On(string id) => ModRepository.Scan(Game).Single(m => m.Id == id).Enabled;

        Assert.Equal("Actors", ModRepository.PackOf("Actors_2X"));
        ModRepository.SetEnabled(Path.Combine(Mods, "Actors_2x"), true);
        Assert.Equal(["Actors"], ModRepository.TurnOffOtherScales(Game, "Actors_2x").Select(m => m.Id));
        Assert.Equal((false, true), (On("Actors"), On("Actors_2x")));

        // And the other way round; another pack and mods that aren't hi-res stay as they were.
        ModRepository.SetEnabled(Path.Combine(Mods, "Actors"), true);
        Assert.Equal(["Actors_2x"], ModRepository.TurnOffOtherScales(Game, "Actors").Select(m => m.Id));
        Assert.Equal((true, false), (On("Actors"), On("Actors_2x")));
        Assert.Equal((true, true), (On("Rooms"), On("Rooms_2x")));
        Assert.Empty(ModRepository.TurnOffOtherScales(Game, "Wide"));
        Assert.Equal((true, true), (On("Wide"), On("Wide_2x")));
    }

    [Theory]
    [InlineData("1.10.0", "1.9.2", true)]
    [InlineData("1.0.0", "1.0.0", false)]
    [InlineData("1.0.0", "", true)]
    [InlineData("", "1.0.0", false)]
    [InlineData("beta", "alpha", true)]
    public void A_version_is_newer_as_versions_compare(string available, string installed, bool newer) =>
        Assert.Equal(newer, ModRepository.IsNewer(available, installed));

    /// <summary>Serves one byte array for any address.</summary>
    private sealed class Serve(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
    }

    [Fact]
    public async Task A_packed_mod_downloads_and_installs_and_one_whose_sha256_differs_is_refused()
    {
        string source = Path.Combine(_dir, "shared", "Wide");
        Directory.CreateDirectory(Path.Combine(source, "rooms"));
        File.WriteAllText(Path.Combine(source, "mod.json"), """{ "enabled": true, "version": "1.3.0", "description": "Wider" }""");
        File.WriteAllText(Path.Combine(source, "rooms", "a.png"), "png");
        string repo = Path.Combine(_dir, "repo");
        var entry = ModRepository.Pack(source, Path.Combine(repo, "zips", "Wide-1.3.0.zip"), repo);
        Assert.Equal(("Wide", "1.3.0", "Images", "zips/Wide-1.3.0.zip"),
            (entry["id"].ToString(), entry["version"].ToString(), entry["category"].ToString(), entry["zip"].ToString()));

        string json = $$"""{ "mods": [ {{entry.ToJsonString()}} ] }""";
        var index = ModRepository.Parse(json, new Uri("https://example.test/mods.json"));
        byte[] zip = File.ReadAllBytes(Path.Combine(repo, "zips", "Wide-1.3.0.zip"));
        using var http = new HttpClient(new Serve(zip));
        await ModRepository.DownloadAsync(http, index.Mods[0], Game);
        var mod = Assert.Single(ModRepository.Scan(Game));
        Assert.Equal(("1.3.0", "Wider"), (mod.Version, mod.Description));
        Assert.True(File.Exists(Path.Combine(mod.Folder, "rooms", "a.png")));

        var tampered = index.Mods[0] with { Sha256 = new string('0', 64) };
        await Assert.ThrowsAsync<InvalidDataException>(() => ModRepository.DownloadAsync(http, tampered, Game));
        Assert.Empty(Directory.GetFiles(Mods)); // the download is gone
    }

    [Fact]
    public void A_packed_mod_keeps_its_empty_folders_when_installed_and_its_mod_json_keeps_symbols_as_they_are()
    {
        string source = Path.Combine(_dir, "shared", "Music");
        Directory.CreateDirectory(Path.Combine(source, "music", "disc 1"));
        Directory.CreateDirectory(Path.Combine(source, "rooms", "022_clring-a"));
        File.WriteAllText(Path.Combine(source, "mod.json"), """{ "description": "the game's 640×480 view" }""");
        string zipFile = Path.Combine(_dir, "repo", "zips", "Music-1.0.0.zip");
        ModRepository.Pack(source, zipFile, Path.Combine(_dir, "repo"));

        Directory.CreateDirectory(Mods);
        using (var zip = System.IO.Compression.ZipFile.OpenRead(zipFile)) ModRepository.Install(zip, "Music", Mods, "1.0.0");
        string folder = Path.Combine(Mods, "Music");
        Assert.True(Directory.Exists(Path.Combine(folder, "music", "disc 1")));
        Assert.True(Directory.Exists(Path.Combine(folder, "rooms", "022_clring-a")));
        string json = File.ReadAllText(Path.Combine(folder, "mod.json")); // rewritten by the install
        Assert.Contains("the game's 640×480 view", json);
        Assert.DoesNotContain("\\u", json);
    }

    [Fact]
    public void A_description_may_be_an_array_of_lines_joined_with_spaces_a_line_ending_in_a_newline_ending_there()
    {
        string wide = Path.Combine(Mods, "Wide");
        Directory.CreateDirectory(wide);
        File.WriteAllText(Path.Combine(wide, "mod.json"), """
            { "description": [ "Plays the game in 16:9,", "beside the 640×480 view. ", "Switch it off for 4:3.\n\n", "Some animations clip." ] }
            """);
        const string text = "Plays the game in 16:9, beside the 640×480 view. Switch it off for 4:3.\n\nSome animations clip.";
        Assert.Equal(text, Assert.Single(ModRepository.Scan(Game)).Description);
        var entry = ModRepository.Pack(wide, Path.Combine(_dir, "repo", "zips", "Wide-1.0.0.zip"), Path.Combine(_dir, "repo"));
        Assert.Equal(text, entry["description"].ToString()); // mods.json gets the joined text, for builds that read only a string
        var index = ModRepository.Parse("""{ "mods": [ { "id": "Wide", "zip": "w.zip", "description": [ "One", "two." ] } ] }""", new Uri("https://example.test/mods.json"));
        Assert.Equal("One two.", Assert.Single(index.Mods).Description);
    }

    [Fact]
    public void A_tester_file_opens_with_its_key_and_is_refused_with_another_or_when_damaged()
    {
        byte[] plain = Encoding.UTF8.GetBytes(new string('x', 100));
        byte[] file = TesterCrypto.Encrypt(plain, "key");
        Assert.NotEqual(file, TesterCrypto.Encrypt(plain, "key")); // a fresh salt and nonce each time
        Assert.Equal(plain, TesterCrypto.Decrypt(file, "key"));
        Assert.Throws<InvalidDataException>(() => TesterCrypto.Decrypt(file, "kez"));
        file[50] ^= 1;
        Assert.Throws<InvalidDataException>(() => TesterCrypto.Decrypt(file, "key"));
    }

    [Fact]
    public void A_tester_file_deploy_py_made_opens_here()
    {
        // The repository template's deploy.py: encrypt(("made by deploy.py " * 3).encode(), "tester key ✓")
        byte[] file = Convert.FromBase64String(
            "TU1VQ1NUSzEB5a2vMBCyH7RbL6jgK6dp0hzJS0gACxNAXS+LiGfYhBU0QbAVxqAUzks56ZhxzLd9hbRH3A4rUzPjZylQDKa7A9tKhdVh0RVPT4gQBYZgsWXu/lJ1YvUoa0Oj80+8iXvEyYTe3mwq1p7VoPFpC7uGWMcxJIVh");
        Assert.Equal(string.Concat(Enumerable.Repeat("made by deploy.py ", 3)), Encoding.UTF8.GetString(TesterCrypto.Decrypt(file, "tester key ✓")));
    }

    /// <summary>Serves each address's path from a table.</summary>
    private sealed class ServeFiles(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(files.TryGetValue(request.RequestUri.AbsolutePath, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    [Fact]
    public async Task A_tester_list_and_its_encrypted_zip_open_and_install_with_the_tester_key()
    {
        string source = Path.Combine(_dir, "shared", "Wide");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "mod.json"), """{ "version": "1.2.0", "description": "Beta" }""");
        string repo = Path.Combine(_dir, "repo");
        var entry = ModRepository.Pack(source, Path.Combine(repo, "plain.zip"), repo);
        byte[] zip = File.ReadAllBytes(Path.Combine(repo, "plain.zip"));
        entry["zip"] = "zips/tester/abc.bin";
        string list = $$"""{ "mods": [ {{entry.ToJsonString()}} ] }""";
        using var http = new HttpClient(new ServeFiles(new()
        {
            ["/tester.json.enc"] = TesterCrypto.Encrypt(Encoding.UTF8.GetBytes(list), "key"),
            ["/zips/tester/abc.bin"] = TesterCrypto.Encrypt(zip, "key"),
        }));

        var index = ModRepository.Parse("""{ "mods": [], "tester": "tester.json.enc" }""", new Uri("https://example.test/mods.json"));
        Assert.Equal(new Uri("https://example.test/tester.json.enc"), index.Tester);
        await Assert.ThrowsAsync<InvalidDataException>(() => ModRepository.FetchTesterAsync(http, index.Tester, "wrong"));
        var tester = Assert.Single(await ModRepository.FetchTesterAsync(http, index.Tester, "key"));
        Assert.True(tester.Tester);
        Assert.Equal(new Uri("https://example.test/zips/tester/abc.bin"), tester.Zip);

        await Assert.ThrowsAsync<InvalidDataException>(() => ModRepository.DownloadAsync(http, tester, Game));
        Assert.Empty(ModRepository.Scan(Game));
        await ModRepository.DownloadAsync(http, tester, Game, testerKey: "key");
        var mod = Assert.Single(ModRepository.Scan(Game));
        Assert.Equal(("1.2.0", "Beta"), (mod.Version, mod.Description));
    }
}

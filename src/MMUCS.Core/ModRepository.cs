using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace MMUCS.Core;

/// <summary>
/// Mods to download: a repository is a <c>mods.json</c> anyone can host (a GitHub Pages site made from the template
/// in <c>mods-repo-template/</c>), listing each mod's id (its folder under _mods), name, category, version,
/// description, and a zip of its folder with that zip's SHA-256 and size:
/// <code>
/// { "name": "MMUCS mods", "mods": [
///   { "id": "WideScreenMod", "name": "Wide screen", "category": "Images", "version": "1.0.0",
///     "description": "…", "zip": "zips/WideScreenMod-1.0.0.zip", "sha256": "…", "size": 123456 } ] }
/// </code>
/// A relative <c>zip</c> is from the mods.json's address. <c>mprobe mods --pack</c> writes the zips and mods.json.
/// <para>
/// Tester versions: <c>"tester": "tester.json.enc"</c> names a second list, encrypted with the tester key
/// (<see cref="TesterCrypto"/>), shaped like mods.json and with its zips encrypted too. Only someone with the key
/// sees what's in it or can open its zips; its zips' sha256 and size are those of the zip before encryption.
/// The repository's deploy.py makes it from tester/&lt;id&gt;/ folders it never commits.
/// </para>
/// An installed mod's mod.json keeps the version it came as (<c>"version"</c>), so an update shows.
/// </summary>
public static class ModRepository
{
    /// <summary>The repository the Mods view starts with.</summary>
    public const string DefaultUrl = "https://haywirephoenix.github.io/MMUCS-mods/mods.json";

    /// <summary>A mod a repository offers.</summary>
    /// <remarks><paramref name="Tester"/>: from the repository's encrypted tester list, its zip encrypted with the tester key.</remarks>
    public sealed record Entry(string Id, string Name, string Category, string Version, string Description, Uri Zip, string Sha256, long Size, bool Tester = false);

    /// <summary>A repository's mods.json: its name, the mods it offers, and its encrypted tester list's address when it has one.</summary>
    public sealed record Index(string Name, List<Entry> Mods, Uri Tester = null);

    /// <summary>A mod in the game's _mods folder: its folder, its mod.json's name, version and description, whether it's on, what kind it is, and its scale (1 unless hi-res).</summary>
    public sealed record Installed(string Id, string Folder, string Name, string Version, string Description, bool Enabled, string Category, int Scale = 1);

    /// <summary>Reads a mods.json (<paramref name="json"/>) found at <paramref name="url"/>; entries without an id or zip are left out.</summary>
    public static Index Parse(string json, Uri url) => Parse(json, url, tester: false);

    private static Index Parse(string json, Uri url, bool tester)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = doc.RootElement;
        static string Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var mods = new List<Entry>();
        if (root.TryGetProperty("mods", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var m in list.EnumerateArray())
            {
                string id = Str(m, "id"), zip = Str(m, "zip");
                if (!IsFolderName(id) || string.IsNullOrEmpty(zip) || !Uri.TryCreate(url, zip, out var zipUrl)) continue;
                long size = m.TryGetProperty("size", out var s) && s.TryGetInt64(out long n) ? n : 0;
                mods.Add(new Entry(id, Str(m, "name") ?? id, Str(m, "category") ?? "Other", Str(m, "version") ?? "", Description(m),
                    zipUrl, Str(m, "sha256")?.ToLowerInvariant(), size, tester));
            }
        Uri testerUrl = !tester && Str(root, "tester") is { Length: > 0 } t && Uri.TryCreate(url, t, out var u) ? u : null;
        return new Index(Str(root, "name") ?? url.Host, mods, testerUrl);
    }

    /// <summary>
    /// The "description" of a mod.json or mods.json entry: a string, or an array of lines kept short to read in the
    /// file, joined with a space. A line ending in "\n" ends there ("…4:3.\n\n" starts a paragraph). "" when there's none.
    /// </summary>
    public static string Description(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("description", out var d)) return "";
        if (d.ValueKind == JsonValueKind.String) return d.GetString();
        if (d.ValueKind != JsonValueKind.Array) return "";
        var text = new System.Text.StringBuilder();
        foreach (var line in d.EnumerateArray())
        {
            if (line.ValueKind != JsonValueKind.String) continue;
            string s = line.GetString().Trim(' ', '\t');
            if (s.Length == 0) continue;
            if (text.Length > 0 && text[^1] != '\n') text.Append(' ');
            text.Append(s);
        }
        return text.ToString().TrimEnd();
    }

    /// <summary>Fetches and reads the mods.json at <paramref name="url"/>.</summary>
    public static async Task<Index> FetchAsync(HttpClient http, Uri url, CancellationToken token = default)
    {
        string json = await http.GetStringAsync(url, token);
        return Parse(json, url);
    }

    /// <summary>
    /// Fetches the repository's encrypted tester list at <paramref name="url"/> (<see cref="Index.Tester"/>) and opens it
    /// with <paramref name="testerKey"/>: its mods, each <see cref="Entry.Tester"/>. A wrong key throws <see cref="InvalidDataException"/>.
    /// </summary>
    public static async Task<List<Entry>> FetchTesterAsync(HttpClient http, Uri url, string testerKey, CancellationToken token = default)
    {
        byte[] file = await http.GetByteArrayAsync(url, token);
        string json = System.Text.Encoding.UTF8.GetString(TesterCrypto.Decrypt(file, testerKey));
        return Parse(json, url, tester: true).Mods;
    }

    /// <summary>Whether <paramref name="id"/> can be a folder under _mods: a plain name, no path in it.</summary>
    public static bool IsFolderName(string id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= 100 && id.IndexOfAny(['/', '\\', ':']) < 0 && id != "." && id != ".." &&
        id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !id.StartsWith('.');

    /// <summary>The mods in the _mods folder beside <paramref name="gameFile"/> that have a mod.json, in name order.</summary>
    public static List<Installed> Scan(string gameFile)
    {
        var mods = new List<Installed>();
        foreach (var mod in GameMods.Load(gameFile))
        {
            var root = mod.Json.RootElement;
            string Str(string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            mods.Add(new Installed(mod.Name, mod.Folder, Str("name") ?? mod.Name, Str("version") ?? "", Description(root), mod.Enabled, CategoryOf(mod), mod.Scale));
        }
        return mods;
    }

    /// <summary>
    /// The hi-res pack a mod folder belongs to: its name without a copy's "_&lt;N&gt;x" ending, so "UpscaledActors" and the
    /// Pack tool's "UpscaledActors_2x" copy of it are one pack at two scales.
    /// </summary>
    public static string PackOf(string id) =>
        System.Text.RegularExpressions.Regex.Replace(id, @"_\d+x$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// Turns off the other scales of hi-res mod <paramref name="id"/>'s pack (<see cref="PackOf"/>) that are on, as it's
    /// switched on: one pack is shown at one scale. Gives the mods it turned off; nothing for a mod that isn't hi-res.
    /// </summary>
    public static List<Installed> TurnOffOtherScales(string gameFile, string id)
    {
        var mods = Scan(gameFile);
        if (mods.Find(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) is not { Scale: > 1 } mod) return [];
        string pack = PackOf(mod.Id);
        var off = mods.Where(m => m != mod && m is { Enabled: true, Scale: > 1 } && PackOf(m.Id).Equals(pack, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var m in off) SetEnabled(m.Folder, false);
        return off;
    }

    /// <summary>What a mod does, by its mod.json and files: Widescreen, Scripts (a script fix), Hi-res (a scale), Music (tracks), Images (rooms/), or Other.</summary>
    public static string CategoryOf(GameMods.Mod mod)
    {
        var kinds = new List<string>();
        if (mod.Widescreen) kinds.Add("Widescreen");
        if (mod.PirateSong) kinds.Add("Scripts");
        if (mod.Scale > 1) kinds.Add("Hi-res");
        else
        {
            if (mod.Json.RootElement.ValueKind == JsonValueKind.Object && mod.Json.RootElement.TryGetProperty("tracks", out _)) kinds.Add("Music");
            if (Directory.Exists(Path.Combine(mod.Folder, "rooms"))) kinds.Add("Images");
        }
        return kinds.Count == 0 ? "Other" : string.Join(", ", kinds);
    }

    /// <summary>Turns the mod in <paramref name="folder"/> on or off (mod.json's "enabled"), keeping the rest of its mod.json.</summary>
    public static void SetEnabled(string folder, bool enabled)
    {
        string file = Path.Combine(folder, "mod.json");
        var root = GameMods.ReadForEdit(file);
        root["enabled"] = enabled;
        GameMods.WriteEdited(file, root);
    }

    /// <summary>The _mods folder beside <paramref name="gameFile"/>, made if it isn't there.</summary>
    public static string CreateFolder(string gameFile)
    {
        string folder = GameMods.Folder(gameFile) ?? throw new InvalidOperationException("No game is open");
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>
    /// Downloads <paramref name="entry"/>'s zip, checks its SHA-256 (when the repository gives one) and installs it
    /// (<see cref="Install"/>). <paramref name="progress"/> hears the share downloaded (0–1) when the size is known.
    /// A tester mod's zip is decrypted with <paramref name="testerKey"/> first.
    /// </summary>
    public static async Task<string> DownloadAsync(HttpClient http, Entry entry, string gameFile, IProgress<double> progress = null,
        string testerKey = null, CancellationToken token = default)
    {
        string modsFolder = CreateFolder(gameFile);
        string temp = Path.Combine(modsFolder, $".{entry.Id}.download");
        try
        {
            using (var response = await http.GetAsync(entry.Zip, HttpCompletionOption.ResponseHeadersRead, token))
            {
                response.EnsureSuccessStatusCode();
                long total = response.Content.Headers.ContentLength ?? entry.Size;
                await using var from = await response.Content.ReadAsStreamAsync(token);
                await using var to = File.Create(temp);
                var buffer = new byte[81920];
                long done = 0;
                int read;
                while ((read = await from.ReadAsync(buffer, token)) > 0)
                {
                    await to.WriteAsync(buffer.AsMemory(0, read), token);
                    done += read;
                    if (total > 0) progress?.Report(Math.Min(1, done / (double)total));
                }
            }
            if (entry.Tester)
            {
                if (string.IsNullOrEmpty(testerKey)) throw new InvalidDataException($"{entry.Id}: a tester mod needs the tester key");
                byte[] plain = TesterCrypto.Decrypt(await File.ReadAllBytesAsync(temp, token), testerKey);
                await File.WriteAllBytesAsync(temp, plain, token);
            }
            if (entry.Sha256 is { Length: > 0 } want)
            {
                string got;
                await using (var f = File.OpenRead(temp)) got = Convert.ToHexString(await SHA256.HashDataAsync(f, token)).ToLowerInvariant();
                if (got != want) throw new InvalidDataException($"{entry.Id}: the download's SHA-256 is {got}, not the repository's {want}");
            }
            using (var zip = ZipFile.OpenRead(temp)) Install(zip, entry.Id, modsFolder, entry.Version);
            return Path.Combine(modsFolder, entry.Id);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    /// <summary>
    /// Unpacks <paramref name="zip"/> as mod <paramref name="id"/> in <paramref name="modsFolder"/>, in place of the one
    /// there: its files are written to a new folder first, then that's swapped in, so a broken zip leaves the old one.
    /// The zip may hold the mod's folder or just its files. A file that would land outside the mod's folder stops it.
    /// The mod stays off or on as it was (on when it's new), and its mod.json gets <paramref name="version"/>.
    /// </summary>
    public static void Install(ZipArchive zip, string id, string modsFolder, string version = null)
    {
        if (!IsFolderName(id)) throw new InvalidDataException($"{id}: not a mod folder name");
        string dest = Path.Combine(modsFolder, id);
        string fresh = Path.Combine(modsFolder, $".{id}.new"), old = Path.Combine(modsFolder, $".{id}.old");
        foreach (var dir in new[] { fresh, old }) if (Directory.Exists(dir)) Directory.Delete(dir, true);
        // A zip of the folder ("WideScreenMod/mod.json", …) or of its files ("mod.json", …).
        var files = zip.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();
        string prefix = (files.Any(e => e.FullName.Replace('\\', '/') == "mod.json") ? "" :
            files.Select(e => e.FullName.Replace('\\', '/')).FirstOrDefault(n => n.EndsWith("/mod.json") && n.Count(c => c == '/') == 1) is { } top
                ? top[..(top.Length - "mod.json".Length)] : null) ?? throw new InvalidDataException($"{id}: the zip has no mod.json");
        string root = Path.GetFullPath(fresh) + Path.DirectorySeparatorChar;
        try
        {
            Directory.CreateDirectory(fresh);
            // Folder entries ("rooms/022_clring-a/"): made even when nothing is in them.
            foreach (var e in zip.Entries.Where(e => string.IsNullOrEmpty(e.Name)))
            {
                string name = e.FullName.Replace('\\', '/');
                if (!name.StartsWith(prefix, StringComparison.Ordinal) || name.Length == prefix.Length) continue;
                string to = Path.GetFullPath(Path.Combine(fresh, name[prefix.Length..]));
                if (!to.StartsWith(root, StringComparison.Ordinal)) throw new InvalidDataException($"{id}: the zip's {e.FullName} would land outside the mod's folder");
                Directory.CreateDirectory(to);
            }
            foreach (var e in files)
            {
                string name = e.FullName.Replace('\\', '/');
                if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                string to = Path.GetFullPath(Path.Combine(fresh, name[prefix.Length..]));
                if (!to.StartsWith(root, StringComparison.Ordinal)) throw new InvalidDataException($"{id}: the zip's {e.FullName} would land outside the mod's folder");
                Directory.CreateDirectory(Path.GetDirectoryName(to));
                e.ExtractToFile(to, overwrite: true);
            }
            // As it was: a mod turned off stays off through an update.
            bool enabled = GameMods.ReadForEdit(Path.Combine(dest, "mod.json"))["enabled"]?.GetValueKind() != JsonValueKind.False;
            string map = Path.Combine(fresh, "mod.json");
            var json = GameMods.ReadForEdit(map);
            json["enabled"] = enabled;
            if (!string.IsNullOrEmpty(version)) json["version"] = version;
            GameMods.WriteEdited(map, json);
            if (Directory.Exists(dest)) Directory.Move(dest, old);
            Directory.Move(fresh, dest);
            if (Directory.Exists(old)) Directory.Delete(old, true);
        }
        catch
        {
            if (Directory.Exists(fresh)) Directory.Delete(fresh, true);
            if (!Directory.Exists(dest) && Directory.Exists(old)) Directory.Move(old, dest);
            throw;
        }
    }

    /// <summary>
    /// Whether <paramref name="available"/> is newer than <paramref name="installed"/>: compared as versions
    /// ("1.10.0" after "1.9.2") when both read as one, else when they differ at all.
    /// </summary>
    public static bool IsNewer(string available, string installed)
    {
        if (string.IsNullOrEmpty(available)) return false;
        if (string.IsNullOrEmpty(installed)) return true;
        return Version.TryParse(available.TrimStart('v'), out var a) && Version.TryParse(installed.TrimStart('v'), out var b)
            ? a > b : !string.Equals(available, installed, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Zips the mod folder <paramref name="folder"/> into <paramref name="zipFile"/> (its files under the mod's folder name)
    /// and gives its mods.json entry, with the zip's address relative to the mods.json in <paramref name="indexFolder"/>.
    /// </summary>
    public static JsonObject Pack(string folder, string zipFile, string indexFolder)
    {
        string id = Path.GetFileName(Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(zipFile)));
        if (File.Exists(zipFile)) File.Delete(zipFile);
        using (var zip = ZipFile.Open(zipFile, ZipArchiveMode.Create))
        {
            // Every folder gets its own entry ("WideScreenMod/music/"), so one left empty (the music a player adds,
            // the pictures of a hi-res mod) is still there once installed.
            // _source (the game-size originals the upscaler keeps) is the game's own art: never shared.
            bool Shared(string path) => !Path.GetRelativePath(folder, path).Replace('\\', '/').Split('/')[0].Equals(Imaging.Upscaling.Upscaler.SourceFolder, StringComparison.Ordinal);
            foreach (var dir in Directory.EnumerateDirectories(folder, "*", SearchOption.AllDirectories).Where(Shared).Order(StringComparer.Ordinal))
                zip.CreateEntry($"{id}/{Path.GetRelativePath(folder, dir).Replace('\\', '/')}/");
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Where(Shared).Order(StringComparer.Ordinal))
                zip.CreateEntryFromFile(file, $"{id}/{Path.GetRelativePath(folder, file).Replace('\\', '/')}", CompressionLevel.Optimal);
        }
        string sha;
        using (var f = File.OpenRead(zipFile)) sha = Convert.ToHexString(SHA256.HashData(f)).ToLowerInvariant();
        var mod = GameMods.ReadForEdit(Path.Combine(folder, "mod.json"));
        string Str(string name, string fallback) => mod[name]?.GetValueKind() == JsonValueKind.String ? mod[name].GetValue<string>() : fallback;
        var probe = new GameMods.Mod(id, folder, true, JsonDocument.Parse(mod.ToJsonString()));
        return new JsonObject
        {
            ["id"] = id,
            ["name"] = Str("name", id),
            ["category"] = Str("category", CategoryOf(probe)),
            ["version"] = Str("version", "1.0.0"),
            ["description"] = Description(probe.Json.RootElement),
            ["zip"] = Path.GetRelativePath(indexFolder, zipFile).Replace('\\', '/'),
            ["sha256"] = sha,
            ["size"] = new FileInfo(zipFile).Length,
        };
    }
}

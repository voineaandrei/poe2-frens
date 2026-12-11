using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Poe2Frens.Agent;

/// <summary>
/// Updates the agent from the public repo's GitHub Releases.
/// The zip's SHA-256 is checked against the digest GitHub publishes for each release file.
/// Only the published single-file exe replaces itself; a dev build (dotnet build / run) just reports the new version.
/// </summary>
static class Updater
{
    const string LatestReleaseUrl = "https://api.github.com/repos/voineaandrei/poe2-frens/releases/latest";
    /// <summary>For testing only: a URL serving a JSON shaped like GitHub's "latest release" answer.</summary>
    const string UrlOverrideVariable = "POE2FRENS_UPDATE_URL";
    const string AssetSuffix = "-win-x64.zip";
    const string ExeName = "Poe2Frens.exe";
    public const string UpdatedFromArg = "--updated-from";

    // Declared before Http: static fields initialize in file order, and CreateClient reads Current.
    public static Version Current { get; } = Normalize(typeof(Updater).Assembly.GetName().Version ?? new Version(0, 0));

    static readonly HttpClient Http = CreateClient();

    public sealed record Release(Version Version, string Tag, string DownloadUrl, string Sha256);

    /// <summary>
    /// True only for the published single-file exe. A dev build has Poe2Frens.dll next to the exe
    /// (and a non-empty Assembly.Location); replacing it would mix versions in bin\.
    /// </summary>
    public static bool CanInstall => string.IsNullOrEmpty(typeof(Updater).Assembly.Location) && Environment.ProcessPath is not null;

    /// <summary>The latest release, if it is newer than this agent; null otherwise.</summary>
    public static async Task<Release?> FindNewerAsync(CancellationToken ct = default)
    {
        var url = Environment.GetEnvironmentVariable(UrlOverrideVariable) is { Length: > 0 } custom ? custom : LatestReleaseUrl;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await Http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null; // no release published yet
        response.EnsureSuccessStatusCode();

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = json.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var parsed))
        {
            Log.Warn($"Update: the latest release's tag '{tag}' isn't a version; ignoring it.");
            return null;
        }
        var version = Normalize(parsed);
        if (version <= Current) return null;

        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? "";
            if (!name.EndsWith(AssetSuffix, StringComparison.OrdinalIgnoreCase)) continue;

            var digest = asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString()! : "";
            if (!digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            {
                Log.Warn($"Update: {name} in {tag} has no SHA-256 digest; not installing it.");
                return null;
            }
            var download = asset.GetProperty("browser_download_url").GetString() ?? "";
            return new Release(version, tag, download, digest["sha256:".Length..].ToLowerInvariant());
        }

        Log.Warn($"Update: release {tag} has no *{AssetSuffix} file.");
        return null;
    }

    /// <summary>Downloads the zip, checks its SHA-256 and unpacks it. Returns the folder holding the new exe.
    /// Progress gets how much is downloaded, from 0 to 1 (only when the server says the size).</summary>
    public static async Task<string> DownloadAsync(Release release, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (Directory.Exists(AppPaths.Update)) Directory.Delete(AppPaths.Update, recursive: true);
        Directory.CreateDirectory(AppPaths.Update);

        var zip = Path.Combine(AppPaths.Update, $"Poe2Frens-{release.Version}{AssetSuffix}");
        using (var response = await Http.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? 0;
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using var file = File.Create(zip);
            var buffer = new byte[256 * 1024];
            long done = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                if (total > 0) progress?.Report((double)done / total);
            }
        }

        string hash;
        await using (var file = File.OpenRead(zip))
            hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
        if (hash != release.Sha256)
            throw new InvalidDataException($"the downloaded file's SHA-256 ({hash}) doesn't match the release ({release.Sha256})");

        // ExtractToDirectory refuses entries that would land outside the folder.
        var folder = Path.Combine(AppPaths.Update, release.Version.ToString());
        ZipFile.ExtractToDirectory(zip, folder);

        var exe = Path.Combine(folder, ExeName);
        if (!File.Exists(exe)) throw new InvalidDataException($"the zip has no {ExeName}");
        var fileVersion = FileVersionInfo.GetVersionInfo(exe).FileVersion;
        if (!Version.TryParse(fileVersion, out var exeVersion) || Normalize(exeVersion) != release.Version)
            throw new InvalidDataException($"the exe in the zip is v{fileVersion}, not {release.Tag}");
        return folder;
    }

    /// <summary>
    /// Puts the new files in place of the running ones and starts the new exe. The caller must exit right after,
    /// without running any code it hasn't run yet: a single-file app loads its assemblies lazily from its own path,
    /// where the new exe is now (TrayApp uses Environment.Exit). The new agent waits for it and, if it is stuck,
    /// closes it (see Program.cs). Windows lets a running exe be renamed, but not overwritten, so the current exe
    /// becomes Poe2Frens.exe.old and is deleted by the next start.
    /// </summary>
    public static void Install(string folder)
    {
        var target = Environment.ProcessPath!;
        var dir = Path.GetDirectoryName(target)!;
        var old = target + ".old";

        if (File.Exists(old) && !TryDelete(old))
        {
            // A previous update's exe that can't be deleted yet (an older agent still closing, an antivirus scan):
            // Windows lets it be renamed. The next start deletes it under its new name too.
            File.Move(old, $"{old}-{DateTime.UtcNow:yyyyMMddHHmmss}");
        }
        File.Move(target, old);
        try
        {
            foreach (var file in Directory.GetFiles(folder))
            {
                // The exe keeps whatever name the user gave it; other files keep theirs.
                var name = Path.GetFileName(file);
                var destination = name.Equals(ExeName, StringComparison.OrdinalIgnoreCase) ? target : Path.Combine(dir, name);
                File.Copy(file, destination, overwrite: true);
            }
        }
        catch
        {
            if (File.Exists(target)) File.Delete(target);
            File.Move(old, target);
            throw;
        }

        var start = new ProcessStartInfo(target) { UseShellExecute = false, WorkingDirectory = dir };
        start.ArgumentList.Add(UpdatedFromArg);
        start.ArgumentList.Add(Current.ToString());
        Process.Start(start);
    }

    /// <summary>Removes what the previous update left behind. Safe to call on every start.</summary>
    public static void CleanUp()
    {
        try
        {
            // Poe2Frens.exe.old, and Poe2Frens.exe.old-<time> left by an Install that couldn't delete it.
            if (Environment.ProcessPath is { } exe)
                foreach (var old in Directory.GetFiles(Path.GetDirectoryName(exe)!, Path.GetFileName(exe) + ".old*"))
                    if (!TryDelete(old)) Log.Warn($"Update: {Path.GetFileName(old)} is still in use; the next start tries again.");
            if (Directory.Exists(AppPaths.Update)) Directory.Delete(AppPaths.Update, recursive: true);
        }
        catch (Exception ex)
        {
            // The old process may still be closing; the next start tries again.
            Log.Warn($"Update: cleanup postponed: {ex.Message}");
        }
    }

    /// <summary>Deletes a file; false when Windows refuses (in use, read-only).</summary>
    static bool TryDelete(string file)
    {
        try
        {
            File.SetAttributes(file, FileAttributes.Normal);   // a read-only copy can't be deleted otherwise
            File.Delete(file);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The version passed with --updated-from by the previous agent, if this start follows an update.</summary>
    public static Version? UpdatedFrom(string[] args)
    {
        var i = Array.IndexOf(args, UpdatedFromArg);
        return i >= 0 && i + 1 < args.Length && Version.TryParse(args[i + 1], out var v) ? v : null;
    }

    /// <summary>1.2 → 1.2.0.0, so "v0.4.0" from a tag compares equal to the assembly's 0.4.0.0.</summary>
    static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));

    static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        // GitHub's API refuses requests without a User-Agent.
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"Poe2Frens-Agent/{Current}");
        return http;
    }
}

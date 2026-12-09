using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace JStarsModLoader.Core;

public sealed class UpdateCheckResult
{
    public bool Success { get; init; }
    public bool UpdateAvailable { get; init; }
    public string Repo { get; init; } = "";
    public string CurrentVersion { get; init; } = AppUpdater.AppVersion;
    public string LatestVersion { get; init; } = "";
    public string TagName { get; init; } = "";
    public string ReleaseName { get; init; } = "";
    public string ReleaseNotes { get; init; } = "";
    public string HtmlUrl { get; init; } = "";
    public string PublishedAt { get; init; } = "";
    public string AssetName { get; init; } = "";
    public string DownloadUrl { get; init; } = "";
    public long AssetSizeBytes { get; init; }
    public string ErrorMessage { get; init; } = "";

    public string SizeText => AssetSizeBytes > 0 ? ModFileMapping.FormatBytes(AssetSizeBytes) : "Unknown size";
}

public static class AppUpdater
{
    public const string AppVersion = "1.2.0";

    // Optional: set to "YourUsername/YourRepo" before building to bake a default GitHub repo into the EXE.
    // Users or distributors can also set it in Settings (config.json -> "update_repo") or drop an "update-repo.txt" file beside JStarsModLoader.exe.
    public const string DefaultUpdateRepo = "MohammedHero7/J-Stars-Mod-Loader";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = true,
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(10),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"JStarsModLoader/{AppVersion}");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    public static string ResolveEffectiveRepo(string? configRepo, string appRootDir)
    {
        string? normalized = NormalizeGitHubRepo(configRepo);
        if (!string.IsNullOrEmpty(normalized)) return normalized;

        string repoFile = Path.Combine(appRootDir, "update-repo.txt");
        if (File.Exists(repoFile))
        {
            try
            {
                string? fromFile = NormalizeGitHubRepo(File.ReadAllText(repoFile));
                if (!string.IsNullOrEmpty(fromFile)) return fromFile;
            }
            catch { }
        }

        return NormalizeGitHubRepo(DefaultUpdateRepo) ?? "";
    }

    public static string? NormalizeGitHubRepo(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        string s = input.Trim();

        // Strip URL prefixes if the user pasted a full GitHub URL
        s = Regex.Replace(s, @"^https?://(www\.)?github\.com/", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"^(www\.)?github\.com/", "", RegexOptions.IgnoreCase);
        s = s.Trim('/');

        string[] parts = s.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;

        string owner = parts[0].Trim();
        string repo = parts[1].Trim();
        if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            repo = repo[..^4];

        if (!Regex.IsMatch(owner, @"^[A-Za-z0-9_.-]+$") || !Regex.IsMatch(repo, @"^[A-Za-z0-9_.-]+$"))
            return null;

        return $"{owner}/{repo}";
    }

    public static Version ParseVersion(string? tagOrVersion)
    {
        if (string.IsNullOrWhiteSpace(tagOrVersion))
            return new Version(0, 0, 0);

        string s = tagOrVersion.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            s = s[1..];

        // Strip prerelease/build metadata (e.g. 1.2.0-beta.1+abc) after the version numbers
        var m = Regex.Match(s, @"\d+(\.\d+){0,3}");
        if (!m.Success) return new Version(0, 0, 0);

        string[] nums = m.Value.Split('.');
        int major = nums.Length > 0 && int.TryParse(nums[0], out int a) ? a : 0;
        int minor = nums.Length > 1 && int.TryParse(nums[1], out int b) ? b : 0;
        int build = nums.Length > 2 && int.TryParse(nums[2], out int c) ? c : 0;
        int rev = nums.Length > 3 && int.TryParse(nums[3], out int d) ? d : 0;
        return nums.Length > 3 ? new Version(major, minor, build, rev) : new Version(major, minor, build);
    }

    public static string GetReleasesPageUrl(string? repoInput)
    {
        string? repo = NormalizeGitHubRepo(repoInput);
        return string.IsNullOrEmpty(repo) ? "https://github.com" : $"https://github.com/{repo}/releases";
    }

    public static async Task<UpdateCheckResult> CheckForUpdateAsync(string repoInput, CancellationToken ct = default)
    {
        string? repo = NormalizeGitHubRepo(repoInput);
        if (string.IsNullOrEmpty(repo))
        {
            return new UpdateCheckResult
            {
                Success = false,
                ErrorMessage = "No valid GitHub repository configured. Enter 'owner/repo' (or a GitHub URL) in Settings -> App Updates.",
            };
        }

        string apiUrl = $"https://api.github.com/repos/{repo}/releases/latest";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));

            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult
                {
                    Success = false,
                    Repo = repo,
                    HtmlUrl = $"https://github.com/{repo}/releases",
                    ErrorMessage = $"No published GitHub Release found for '{repo}'. Create a Release on GitHub (not a draft) and attach the Mod Loader .zip.",
                };
            }
            if (resp.StatusCode == HttpStatusCode.Forbidden)
            {
                return new UpdateCheckResult
                {
                    Success = false,
                    Repo = repo,
                    HtmlUrl = $"https://github.com/{repo}/releases",
                    ErrorMessage = "GitHub API rate limit reached or repository is private. Try again shortly or open Releases in your browser.",
                };
            }
            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult
                {
                    Success = false,
                    Repo = repo,
                    HtmlUrl = $"https://github.com/{repo}/releases",
                    ErrorMessage = $"GitHub API returned HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}).",
                };
            }

            string json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string tagName = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? "") : "";
            string relName = root.TryGetProperty("name", out var nameEl) ? (nameEl.GetString() ?? "") : "";
            string body = root.TryGetProperty("body", out var bodyEl) ? (bodyEl.GetString() ?? "") : "";
            string htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? (urlEl.GetString() ?? $"https://github.com/{repo}/releases") : $"https://github.com/{repo}/releases";
            string publishedAt = root.TryGetProperty("published_at", out var pubEl) ? (pubEl.GetString() ?? "") : "";

            string bestAssetName = "";
            string bestDownloadUrl = "";
            long bestSize = 0;

            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                var candidates = new List<(string Name, string Url, long Size, int Score)>();
                foreach (var a in assetsEl.EnumerateArray())
                {
                    string aName = a.TryGetProperty("name", out var an) ? (an.GetString() ?? "") : "";
                    string aUrl = a.TryGetProperty("browser_download_url", out var au) ? (au.GetString() ?? "") : "";
                    long aSize = a.TryGetProperty("size", out var asz) && asz.TryGetInt64(out long sz) ? sz : 0;
                    if (string.IsNullOrWhiteSpace(aName) || string.IsNullOrWhiteSpace(aUrl)) continue;

                    string lower = aName.ToLowerInvariant();
                    if (lower.Contains("example-mod-template") || lower.Contains("addon-")) continue;

                    int score = 0;
                    if (lower.EndsWith(".zip"))
                    {
                        score = 100;
                        if (lower.Contains("modloader") || lower.Contains("mod-loader") || lower.Contains("j-stars") || lower.Contains("jstars"))
                            score = 200;
                    }
                    else if (lower.Equals("jstarsmodloader.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        score = 150;
                    }

                    if (score > 0)
                        candidates.Add((aName, aUrl, aSize, score));
                }

                var best = candidates.OrderByDescending(c => c.Score).ThenByDescending(c => c.Size).FirstOrDefault();
                if (!string.IsNullOrEmpty(best.Url))
                {
                    bestAssetName = best.Name;
                    bestDownloadUrl = best.Url;
                    bestSize = best.Size;
                }
            }

            Version currentVer = ParseVersion(AppVersion);
            Version latestVer = ParseVersion(string.IsNullOrWhiteSpace(tagName) ? relName : tagName);
            string latestStr = latestVer > new Version(0, 0, 0) ? latestVer.ToString(3) : tagName.TrimStart('v', 'V');
            bool updateAvail = latestVer > currentVer;

            return new UpdateCheckResult
            {
                Success = true,
                UpdateAvailable = updateAvail,
                Repo = repo,
                CurrentVersion = AppVersion,
                LatestVersion = latestStr,
                TagName = tagName,
                ReleaseName = string.IsNullOrWhiteSpace(relName) ? tagName : relName,
                ReleaseNotes = string.IsNullOrWhiteSpace(body) ? "No release notes provided." : body.Trim(),
                HtmlUrl = htmlUrl,
                PublishedAt = publishedAt,
                AssetName = bestAssetName,
                DownloadUrl = bestDownloadUrl,
                AssetSizeBytes = bestSize,
            };
        }
        catch (TaskCanceledException)
        {
            return new UpdateCheckResult
            {
                Success = false,
                Repo = repo,
                ErrorMessage = ct.IsCancellationRequested ? "Update check cancelled." : "Connection to GitHub timed out.",
            };
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult
            {
                Success = false,
                Repo = repo,
                ErrorMessage = $"Could not check for updates: {ex.Message}",
            };
        }
    }

    public static async Task<string> DownloadUpdateFileAsync(
        string downloadUrl,
        string assetName,
        IProgress<(long BytesReceived, long TotalBytes)>? progress,
        CancellationToken ct = default)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "JStarsModLoader_Update");
        string downloadDir = Path.Combine(tempRoot, "download");
        Directory.CreateDirectory(downloadDir);

        string safeName = string.IsNullOrWhiteSpace(assetName) ? "update.zip" : Path.GetFileName(assetName);
        string destPath = Path.Combine(downloadDir, safeName);
        if (File.Exists(destPath)) File.Delete(destPath);

        using var req = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        long totalBytes = resp.Content.Headers.ContentLength ?? -1;
        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);

        byte[] buffer = new byte[65536];
        long received = 0;
        int read;
        while ((read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            received += read;
            progress?.Report((received, totalBytes));
        }

        return destPath;
    }

    /// <summary>
    /// Validates and stages an update package (.zip or JStarsModLoader.exe) into %TEMP%\JStarsModLoader_Update\stage,
    /// then launches a detached PowerShell helper that waits for this process to exit, replaces ONLY app/runtime files
    /// (never touching mods/, backups/, config.json, or deploy-state.json), and relaunches JStarsModLoader.exe.
    /// </summary>
    public static void StageAndLaunchUpdater(
        string packagePath,
        string appRootDir,
        bool reapplyModdedRuntime,
        string? targetVersion)
    {
        if (!File.Exists(packagePath))
            throw new FileNotFoundException("Update package not found.", packagePath);

        string tempRoot = Path.Combine(Path.GetTempPath(), "JStarsModLoader_Update");
        string stageRoot = Path.Combine(tempRoot, "stage");
        if (Directory.Exists(stageRoot))
            Directory.Delete(stageRoot, true);
        Directory.CreateDirectory(stageRoot);

        string payloadDir = stageRoot;
        string ext = Path.GetExtension(packagePath).ToLowerInvariant();
        if (ext == ".zip")
        {
            ZipFile.ExtractToDirectory(packagePath, stageRoot, overwriteFiles: true);
            // Auto-unwrap a single top-level folder inside the ZIP if present
            var topFiles = Directory.GetFiles(stageRoot);
            var topDirs = Directory.GetDirectories(stageRoot);
            if (topFiles.Length == 0 && topDirs.Length == 1)
                payloadDir = topDirs[0];
        }
        else if (ext == ".exe")
        {
            File.Copy(packagePath, Path.Combine(stageRoot, "JStarsModLoader.exe"), overwrite: true);
        }
        else
        {
            throw new InvalidOperationException("Update package must be a .zip release archive or JStarsModLoader.exe.");
        }

        // Collect strictly whitelisted app/runtime files to update (NEVER touches mods/, backups/, config.json, deploy-state.json)
        var stagedRelFiles = new List<string>();

        void AddIfPresent(string relPath)
        {
            string full = Path.Combine(payloadDir, relPath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full))
                stagedRelFiles.Add(relPath.Replace('/', Path.DirectorySeparatorChar));
        }

        AddIfPresent("JStarsModLoader.exe");
        AddIfPresent("README.md");
        AddIfPresent("Example-Mod-Template.zip");
        AddIfPresent("update-repo.txt");

        string stagedRuntimeDir = Path.Combine(payloadDir, "runtime");
        if (Directory.Exists(stagedRuntimeDir))
        {
            foreach (string f in Directory.GetFiles(stagedRuntimeDir, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(payloadDir, f);
                stagedRelFiles.Add(rel);
            }
        }

        bool hasAppExe = stagedRelFiles.Any(f => f.Equals("JStarsModLoader.exe", StringComparison.OrdinalIgnoreCase));
        bool hasRuntime = stagedRelFiles.Any(f => f.EndsWith("jstars_runtime_modded.exe", StringComparison.OrdinalIgnoreCase));
        if (!hasAppExe && !hasRuntime)
        {
            throw new InvalidOperationException(
                "The selected update archive does not contain JStarsModLoader.exe or runtime\\jstars_runtime_modded.exe.\n" +
                "Make sure you selected a J-Stars Mod Loader release ZIP (not a game mod ZIP).");
        }

        if (hasRuntime && reapplyModdedRuntime)
        {
            if (Process.GetProcessesByName("jstars_runtime").Length > 0)
            {
                throw new InvalidOperationException(
                    "J-Stars Victory VS+ (jstars_runtime.exe) is currently running.\n" +
                    "Please close the game before applying a runtime update.");
            }
        }

        int currentPid = Environment.ProcessId;
        string cleanAppRoot = Path.GetFullPath(appRootDir).TrimEnd('\\');
        string scriptPath = Path.Combine(tempRoot, "apply_update.ps1");

        var relaunchArgs = new List<string>();
        if (!string.IsNullOrWhiteSpace(targetVersion))
            relaunchArgs.Add($"--updated \"{targetVersion.Trim()}\"");
        if (reapplyModdedRuntime && hasRuntime)
            relaunchArgs.Add("--reapply-runtime");

        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
        sb.AppendLine($"$parentPid = {currentPid}");
        sb.AppendLine($"$payloadDir = '{EscapePsSingleQuoted(payloadDir)}'");
        sb.AppendLine($"$appRoot = '{EscapePsSingleQuoted(cleanAppRoot)}'");
        sb.AppendLine($"$tempRoot = '{EscapePsSingleQuoted(tempRoot)}'");
        sb.AppendLine("for ($i = 0; $i -lt 80; $i++) {");
        sb.AppendLine("    if (-not (Get-Process -Id $parentPid -ErrorAction SilentlyContinue)) { break }");
        sb.AppendLine("    Start-Sleep -Milliseconds 250");
        sb.AppendLine("}");
        sb.AppendLine("Start-Sleep -Milliseconds 400");
        sb.AppendLine("$files = @(");
        foreach (string rel in stagedRelFiles)
        {
            sb.AppendLine($"    '{EscapePsSingleQuoted(rel)}'");
        }
        sb.AppendLine(")");
        sb.AppendLine("foreach ($rel in $files) {");
        sb.AppendLine("    $src = Join-Path $payloadDir $rel");
        sb.AppendLine("    $dst = Join-Path $appRoot $rel");
        sb.AppendLine("    $dstDir = Split-Path -Parent $dst");
        sb.AppendLine("    if ($dstDir -and -not (Test-Path $dstDir)) { New-Item -ItemType Directory -Path $dstDir -Force | Out-Null }");
        sb.AppendLine("    for ($try = 0; $try -lt 15; $try++) {");
        sb.AppendLine("        try {");
        sb.AppendLine("            Copy-Item -LiteralPath $src -Destination $dst -Force -ErrorAction Stop");
        sb.AppendLine("            break");
        sb.AppendLine("        } catch {");
        sb.AppendLine("            Start-Sleep -Milliseconds 350");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine("$exe = Join-Path $appRoot 'JStarsModLoader.exe'");
        sb.AppendLine("if (Test-Path $exe) {");
        if (relaunchArgs.Count > 0)
        {
            string argStr = string.Join(" ", relaunchArgs);
            sb.AppendLine($"    Start-Process -FilePath $exe -ArgumentList '{EscapePsSingleQuoted(argStr)}' -WorkingDirectory $appRoot");
        }
        else
        {
            sb.AppendLine("    Start-Process -FilePath $exe -WorkingDirectory $appRoot");
        }
        sb.AppendLine("}");
        sb.AppendLine("Start-Sleep -Seconds 2");
        sb.AppendLine("Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue");

        File.WriteAllText(scriptPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        Process.Start(psi);
    }

    private static string EscapePsSingleQuoted(string value) => value.Replace("'", "''");
}

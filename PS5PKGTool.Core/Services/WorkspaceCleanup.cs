using System.Diagnostics;
using System.Text.RegularExpressions;

namespace PS5PKGTool.Core.Services;

/// <summary>Outcome of a working directory cleanup pass.</summary>
public sealed class WorkspaceCleanupResult
{
    public int RemovedFiles { get; set; }
    public int RemovedDirectories { get; set; }
    public long BytesFreed { get; set; }
    public List<string> RemovedPaths { get; init; } = [];
    public int RemovedEntries => RemovedFiles + RemovedDirectories;

    internal void Add(WorkspaceCleanupResult other)
    {
        RemovedFiles += other.RemovedFiles;
        RemovedDirectories += other.RemovedDirectories;
        BytesFreed += other.BytesFreed;
        RemovedPaths.AddRange(other.RemovedPaths);
    }
}

/// <summary>
/// Removes stale working directory data left behind by package builds and image conversions. Both builders
/// delete their own workspace on normal completion, but a crash, a force-close or a power loss can
/// leave multi-GB files in the system temp folder (or the configured workspace), and a package
/// build can leave its hidden <c>.ps5pkgtool-&lt;id&gt;</c> job folder beside the output file. Only
/// the engines' and the app's well-known names are considered, and files still in use are skipped.
/// </summary>
public static class WorkspaceCleanup
{
    private const string JobDirectoryPrefix = ".ps5pkgtool-";

    private static readonly Regex PublisherTempName = new(
        @"^libprospero-publisher-[0-9a-f]{32}\.(pfs_image\.dat|naps_pkg_layout\.dat|outer\.pfs)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PsmtTempName = new(
        @"^psmt_pfs_[0-9a-f]{32}\.(raw|kpfs|pfsc)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // LibProsperoPkg names its intermediate files ".<output name>.<guid>.<suffix>".
    private static readonly Regex DotTempName = new(
        @"^\..+\.[0-9a-f]{32}\.(build\.tmp|cnt\.tmp|inner\.tmp|layout\.tmp|encoded)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] BuildGroups = ["convert", "pkg-image", "Preview"];

    /// <summary>The working directory. A blank setting means the system temp folder.</summary>
    public static string ResolveRoot(string? workspace) =>
        string.IsNullOrWhiteSpace(workspace)
            ? Path.GetTempPath()
            : Path.GetFullPath(workspace.Trim());

    /// <summary>
    /// The folders a full cleanup pass looks in: the configured workspace, the system temp folder
    /// (data from before a custom working directory was chosen stays there), and each output folder
    /// (for interrupted <c>.ps5pkgtool-&lt;id&gt;</c> build folders). Duplicates and missing folders
    /// are dropped.
    /// </summary>
    public static IReadOnlyList<string> ScanRoots(string? workspace, IEnumerable<string?>? outputDirectories = null)
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? path, bool blankMeansTemp)
        {
            if (!blankMeansTemp && string.IsNullOrWhiteSpace(path)) return;
            string? resolved = TryResolveExisting(path);
            if (resolved is not null && seen.Add(resolved)) roots.Add(resolved);
        }
        Add(workspace, blankMeansTemp: true);
        Add(null, blankMeansTemp: true);
        if (outputDirectories is not null)
            foreach (string? output in outputDirectories) Add(output, blankMeansTemp: false);
        return roots;
    }

    /// <summary>
    /// Cleans the configured workspace, the system temp folder when a custom workspace is set, and
    /// interrupted build folders in each of <paramref name="outputDirectories"/>.
    /// </summary>
    public static WorkspaceCleanupResult CleanAll(string? workspace, IEnumerable<string?>? outputDirectories,
        DateTime cutoffUtc, bool dryRun = false, Action<string>? log = null,
        IEnumerable<string?>? extraDirectories = null)
    {
        var result = new WorkspaceCleanupResult();
        var scratchRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? scratch in new[] { workspace, null })
        {
            string? resolved = TryResolveExisting(scratch);
            if (resolved is null || !scratchRoots.Add(resolved)) continue;
            result.Add(Clean(resolved, cutoffUtc, dryRun, log));
        }
        if (outputDirectories is not null)
        {
            var outputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string? output in outputDirectories)
            {
                if (string.IsNullOrWhiteSpace(output)) continue;
                string? resolved = TryResolveExisting(output);
                if (resolved is null || !outputs.Add(resolved)) continue;
                result.Add(CleanJobDirectories(resolved, cutoffUtc, dryRun, log));
            }
        }
        if (extraDirectories is not null)
        {
            var extras = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string? extra in extraDirectories)
            {
                if (string.IsNullOrWhiteSpace(extra)) continue;
                string? resolved = TryResolveExisting(extra);
                if (resolved is null || !extras.Add(resolved)) continue;
                result.Add(Clean(resolved, cutoffUtc, dryRun, log));
            }
        }
        return result;
    }

    /// <summary>
    /// Removes known stale working directory entries whose last write is at or before
    /// <paramref name="cutoffUtc"/>. A ProsperoPkgTool workspace whose owner process is no longer
    /// alive is removed regardless of age. When <paramref name="dryRun"/> is true nothing is deleted.
    /// </summary>
    public static WorkspaceCleanupResult Clean(string? workspace, DateTime cutoffUtc, bool dryRun = false,
        Action<string>? log = null)
    {
        var result = new WorkspaceCleanupResult();
        string? root = TryResolveExisting(workspace);
        if (root is null) return result;

        var candidates = new List<CleanupCandidate>();
        try
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(root))
            {
                if (IsReparsePoint(entry)) continue;
                string name = Path.GetFileName(entry);
                if (Directory.Exists(entry))
                {
                    if (IsProsperoWorkspace(name))
                    {
                        bool orphan = HasDeadOwner(entry);
                        if (orphan || IsOld(entry, cutoffUtc))
                            candidates.Add(new CleanupCandidate(entry, IsDirectory: true));
                    }
                    else if (IsAppStagingDirectory(name) && IsOld(entry, cutoffUtc))
                    {
                        candidates.Add(new CleanupCandidate(entry, IsDirectory: true));
                    }
                    else if (IsJobDirectory(name) && IsOld(entry, cutoffUtc))
                    {
                        // The workspace can double as the output folder.
                        candidates.Add(new CleanupCandidate(entry, IsDirectory: true, CheckOpenFiles: true));
                    }
                    else if (IsDrmOverlayDirectory(name) && IsOld(entry, cutoffUtc))
                    {
                        // DRM overlays live beside the source dump, not in the workspace.
                        candidates.Add(new CleanupCandidate(entry, IsDirectory: true, CheckOpenFiles: true));
                    }
                    else if (string.Equals(name, "PS5PKGTool", StringComparison.OrdinalIgnoreCase))
                    {
                        AddBuildGroupCandidates(entry, cutoffUtc, candidates);
                    }
                }
                else if (IsEngineTempFile(name) && IsOld(entry, cutoffUtc))
                {
                    candidates.Add(new CleanupCandidate(entry, IsDirectory: false));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return result;
        }

        Remove(root, candidates, dryRun, result, log);
        return result;
    }

    /// <summary>
    /// Removes interrupted <c>.ps5pkgtool-&lt;id&gt;</c> build folders (and the in-progress package
    /// inside them) from an output folder. A folder that still has a file open is left alone.
    /// </summary>
    public static WorkspaceCleanupResult CleanJobDirectories(string? outputDirectory, DateTime cutoffUtc,
        bool dryRun = false, Action<string>? log = null)
    {
        var result = new WorkspaceCleanupResult();
        if (string.IsNullOrWhiteSpace(outputDirectory)) return result;
        string? root = TryResolveExisting(outputDirectory);
        if (root is null) return result;

        var candidates = new List<CleanupCandidate>();
        try
        {
            foreach (string entry in Directory.EnumerateDirectories(root, JobDirectoryPrefix + "*"))
            {
                if (IsReparsePoint(entry)) continue;
                if (IsJobDirectory(Path.GetFileName(entry)) && IsOld(entry, cutoffUtc))
                    candidates.Add(new CleanupCandidate(entry, IsDirectory: true, CheckOpenFiles: true));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return result;
        }

        Remove(root, candidates, dryRun, result, log);
        return result;
    }

    private static void Remove(string root, List<CleanupCandidate> candidates, bool dryRun,
        WorkspaceCleanupResult result, Action<string>? log)
    {
        foreach (CleanupCandidate candidate in candidates)
        {
            try
            {
                if (!IsSafeChild(root, candidate.Path)) continue;
                if (candidate.IsDirectory)
                {
                    if (HasLiveOwner(candidate.Path)) continue;
                    if (candidate.CheckOpenFiles && ContainsOpenFile(candidate.Path)) continue;
                    long bytes = DirectorySize(candidate.Path);
                    if (!dryRun)
                    {
                        Directory.Delete(candidate.Path, recursive: true);
                        log?.Invoke($"Removed leftover working directory folder {candidate.Path} ({bytes:N0} bytes).");
                    }
                    result.RemovedDirectories++;
                    result.BytesFreed += bytes;
                    result.RemovedPaths.Add(candidate.Path);
                }
                else
                {
                    long bytes = SafeLength(candidate.Path);
                    if (!CanOpenExclusive(candidate.Path)) continue;
                    if (!dryRun)
                    {
                        File.Delete(candidate.Path);
                        log?.Invoke($"Removed leftover working directory file {candidate.Path} ({bytes:N0} bytes).");
                    }
                    result.RemovedFiles++;
                    result.BytesFreed += bytes;
                    result.RemovedPaths.Add(candidate.Path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                           NotSupportedException or PathTooLongException)
            {
                // A running build may hold the file or folder open; leave it for the next pass.
            }
        }
    }

    private static string? TryResolveExisting(string? path)
    {
        try
        {
            string root = ResolveRoot(path);
            if (!Directory.Exists(root)) return null;
            return Path.TrimEndingDirectorySeparator(root);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or
                                       NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsReparsePoint(string entry)
    {
        try
        {
            return (File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool IsProsperoWorkspace(string name) =>
        name.Length == "libprospero-".Length + 32 &&
        name.StartsWith("libprospero-", StringComparison.OrdinalIgnoreCase) &&
        IsHex32(name.AsSpan("libprospero-".Length));

    private static bool IsAppStagingDirectory(string name) =>
        name.StartsWith("PS5PKGTool-image-", StringComparison.OrdinalIgnoreCase) &&
        IsHex32(name.AsSpan("PS5PKGTool-image-".Length));

    /// <summary>
    /// A package build's private output folder (<c>.ps5pkgtool-&lt;32 hex&gt;</c>). DRM overlays are
    /// matched separately by <see cref="IsDrmOverlayDirectory"/>.
    /// </summary>
    private static bool IsJobDirectory(string name) =>
        name.Length == JobDirectoryPrefix.Length + 32 &&
        name.StartsWith(JobDirectoryPrefix, StringComparison.OrdinalIgnoreCase) &&
        IsHex32(name.AsSpan(JobDirectoryPrefix.Length));

    /// <summary>
    /// LibProsperoPkg's DRM override overlay (<c>.ps5pkgtool-drm-&lt;32 hex&gt;</c>), created beside
    /// the source dump. It is temporary and is deleted after a normal or cancelled build.
    /// </summary>
    private static bool IsDrmOverlayDirectory(string name)
    {
        const string prefix = JobDirectoryPrefix + "drm-";
        return name.Length == prefix.Length + 32 &&
               name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
               IsHex32(name.AsSpan(prefix.Length));
    }

    private static bool IsEngineTempFile(string name) =>
        PublisherTempName.IsMatch(name) || PsmtTempName.IsMatch(name) || DotTempName.IsMatch(name);

    private static bool IsHex32(ReadOnlySpan<char> value)
    {
        if (value.Length != 32) return false;
        foreach (char character in value)
        {
            bool hex = character is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
            if (!hex) return false;
        }
        return true;
    }

    private static void AddBuildGroupCandidates(string appDirectory, DateTime cutoffUtc,
        List<CleanupCandidate> candidates)
    {
        foreach (string group in BuildGroups)
        {
            string groupDirectory = Path.Combine(appDirectory, group);
            if (!Directory.Exists(groupDirectory)) continue;
            try
            {
                foreach (string child in Directory.EnumerateDirectories(groupDirectory))
                {
                    string name = Path.GetFileName(child);
                    if (name.Length == 32 && IsHex32(name.AsSpan()) && IsOld(child, cutoffUtc))
                        candidates.Add(new CleanupCandidate(child, IsDirectory: true));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static bool IsOld(string path, DateTime cutoffUtc)
    {
        try { return File.GetLastWriteTimeUtc(path) <= cutoffUtc; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool HasDeadOwner(string directory)
    {
        try
        {
            string lockPath = Path.Combine(directory, "build.lock");
            if (!File.Exists(lockPath)) return false;
            string[] lines = File.ReadAllLines(lockPath);
            if (lines.Length < 3) return false;
            if (!string.Equals(lines[2].Trim(), Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!int.TryParse(lines[0].Trim(), out int pid)) return false;
            return !IsProcessAlive(pid);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool HasLiveOwner(string directory)
    {
        try
        {
            string lockPath = Path.Combine(directory, "build.lock");
            if (!File.Exists(lockPath)) return false;
            string[] lines = File.ReadAllLines(lockPath);
            if (lines.Length < 3) return false;
            if (!string.Equals(lines[2].Trim(), Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                return false;
            return int.TryParse(lines[0].Trim(), out int pid) && IsProcessAlive(pid);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>True when any file in the tree cannot be opened exclusively (a build is writing it).</summary>
    private static bool ContainsOpenFile(string directory)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                if (IsReparsePoint(file)) continue;
                if (!CanOpenExclusive(file)) return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool CanOpenExclusive(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static long DirectorySize(string directory)
    {
        long total = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                var info = new FileInfo(file);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                total += info.Length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return total;
    }

    private static bool IsSafeChild(string root, string path)
    {
        string full = Path.GetFullPath(path);
        string prefix = root + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private readonly record struct CleanupCandidate(string Path, bool IsDirectory, bool CheckOpenFiles = false);
}

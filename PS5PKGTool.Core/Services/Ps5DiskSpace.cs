using ProsperoPkgTool.Containers;

namespace PS5PKGTool.Core.Services;

/// <summary>Free-space preflight outcome, mirroring the engine without exposing its types.</summary>
public enum Ps5DiskSpaceStatus
{
    Ok,
    NearLimit,
    Insufficient
}

/// <summary>Result of a free-space preflight, with a human-readable description.</summary>
public readonly record struct Ps5DiskSpaceCheck(Ps5DiskSpaceStatus Status, string Message);

/// <summary>
/// Thin facade over the engine's <see cref="DiskSpaceGuard"/> so the UI layer does not reference the
/// engine assembly directly.
/// </summary>
public static class Ps5DiskSpace
{
    /// <summary>Estimates and checks free space for a package build.</summary>
    /// <param name="rawPayloadBytes">Source payload upper bound (dump total, or image file length).</param>
    /// <param name="outputPath">Destination package path.</param>
    /// <param name="tempDirectory">Workspace folder, or null for the system temp folder.</param>
    public static Ps5DiskSpaceCheck Check(long rawPayloadBytes, string outputPath, string? tempDirectory)
    {
        DiskSpaceReport report = DiskSpaceGuard.Check(
            DiskSpaceGuard.Estimate(rawPayloadBytes, outputPath, tempDirectory));
        Ps5DiskSpaceStatus status = report.Status switch
        {
            DiskSpaceStatus.Insufficient => Ps5DiskSpaceStatus.Insufficient,
            DiskSpaceStatus.NearLimit => Ps5DiskSpaceStatus.NearLimit,
            _ => Ps5DiskSpaceStatus.Ok
        };
        return new Ps5DiskSpaceCheck(status, DiskSpaceGuard.Describe(report));
    }

    /// <summary>
    /// Free-space preflight for an extract-then-build: the extracted staging tree plus the build's
    /// temp workspace and output, measured against the affected volumes.
    /// </summary>
    public static Ps5DiskSpaceCheck CheckStagedImage(long rawPayloadBytes, long stagingBytes,
        string outputPath, string? tempDirectory)
    {
        var requirements = DiskSpaceGuard.Estimate(rawPayloadBytes, outputPath, tempDirectory).ToList();
        if (stagingBytes > 0)
        {
            string tempRoot = Path.GetPathRoot(Path.GetFullPath(tempDirectory ?? Path.GetTempPath())) ?? string.Empty;
            int index = requirements.FindIndex(requirement =>
                string.Equals(requirement.Root, tempRoot, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                requirements[index] = requirements[index] with
                {
                    Bytes = requirements[index].Bytes + stagingBytes,
                    What = requirements[index].What + " + staging tree",
                };
            }
            else
            {
                requirements.Add(new SpaceRequirement(tempRoot, stagingBytes, "staging tree"));
            }
        }

        DiskSpaceReport report = DiskSpaceGuard.Check(requirements);
        Ps5DiskSpaceStatus status = report.Status switch
        {
            DiskSpaceStatus.Insufficient => Ps5DiskSpaceStatus.Insufficient,
            DiskSpaceStatus.NearLimit => Ps5DiskSpaceStatus.NearLimit,
            _ => Ps5DiskSpaceStatus.Ok,
        };
        return new Ps5DiskSpaceCheck(status, DiskSpaceGuard.Describe(report));
    }

    /// <summary>
    /// Free-space preflight for a conversion: an optional staging tree on the workspace volume plus
    /// the target image on the output volume. The requirements collapse into one when both live on
    /// the same volume, because the tree and the image peak at the same time. The estimate is
    /// advisory; callers may warn and continue.
    /// </summary>
    public static Ps5DiskSpaceCheck CheckConversion(long treeBytes, long outputBytes,
        string outputPath, string? tempDirectory, bool extractsTree, long existingOutputBytes = 0,
        Func<string, long>? freeSpaceProbe = null)
    {
        long tree = Math.Max(0, treeBytes);
        long output = Math.Max(0, outputBytes) + Math.Max(0, existingOutputBytes);
        string outputRoot = RootOf(outputPath);
        var requirements = new List<SpaceRequirement>();
        if (extractsTree && tree > 0)
        {
            string tempRoot = RootOf(string.IsNullOrWhiteSpace(tempDirectory)
                ? Path.GetTempPath()
                : tempDirectory.Trim());
            if (string.Equals(tempRoot, outputRoot, StringComparison.OrdinalIgnoreCase))
            {
                requirements.Add(new SpaceRequirement(tempRoot, tree + output, "working tree + output image"));
            }
            else
            {
                requirements.Add(new SpaceRequirement(tempRoot, tree, "working tree"));
                requirements.Add(new SpaceRequirement(outputRoot, output, "output image"));
            }
        }
        else
        {
            requirements.Add(new SpaceRequirement(outputRoot, output, "output image"));
        }

        if (requirements.All(requirement => requirement.Bytes <= 0))
            return new Ps5DiskSpaceCheck(Ps5DiskSpaceStatus.Ok, "free space estimate unavailable");

        DiskSpaceReport report = DiskSpaceGuard.Check(requirements, freeSpaceProbe);
        Ps5DiskSpaceStatus status = report.Status switch
        {
            DiskSpaceStatus.Insufficient => Ps5DiskSpaceStatus.Insufficient,
            DiskSpaceStatus.NearLimit => Ps5DiskSpaceStatus.NearLimit,
            _ => Ps5DiskSpaceStatus.Ok
        };
        return new Ps5DiskSpaceCheck(status, DiskSpaceGuard.Describe(report));
    }

    /// <summary>True when the exception is the operating system's disk-full failure.</summary>
    public static bool IsDiskFull(Exception exception) =>
        exception is IOException io && (io.HResult & 0xFFFF) is 0x27 or 0x70;

    /// <summary>True when the exception is the engine's insufficient-free-space failure.</summary>
    public static bool IsInsufficient(Exception exception) => exception is ProsperoInsufficientSpaceException;

    /// <summary>Creates the engine's insufficient-space exception from a preflight result.</summary>
    public static Exception Insufficient(Ps5DiskSpaceCheck check) =>
        new ProsperoInsufficientSpaceException(check.Message, 0, 0, string.Empty);

    /// <summary>The engine's free-space message for an insufficient-space exception.</summary>
    public static string Describe(Exception exception) =>
        exception is ProsperoInsufficientSpaceException space ? space.Message : exception.Message;

    /// <summary>
    /// Measures the raw payload of a dump folder or image without throwing, optionally reporting the
    /// number of files scanned so a long estimate still shows activity in the task UI.
    /// </summary>
    public static long EstimatePayloadBytes(string source, Action<long>? filesScanned = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (Directory.Exists(source))
            {
                long total = 0;
                long files = 0;
                foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                {
                    total += new FileInfo(file).Length;
                    files++;
                    if ((files & 2047) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        filesScanned?.Invoke(files);
                    }
                }
                filesScanned?.Invoke(files);
                return total;
            }
            if (File.Exists(source)) return new FileInfo(source).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return 0;
    }

    private static string RootOf(string path)
    {
        try
        {
            return Path.GetPathRoot(Path.GetFullPath(path)) ?? path;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }
}

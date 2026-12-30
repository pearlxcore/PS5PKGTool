using PS5PKGTool.Core.Builders;
using PS5PKGTool.Core.Services;

namespace PS5PKGTool.Core.Backends;

/// <summary>
/// The LibProsperoPkg 3.0 backend (release tag v3.0), loaded in its own isolated context by
/// <see cref="LibProsperoPkg30"/>. The 3.0 builder emits kstuff-ng fake-signed debug packages
/// (plaintext inner image, license files, always-signed programs). It builds large titles
/// (block I/O, no 2 GiB limit), always signs every program and injects the publishing-tools
/// right.sprx, packs with a single Compress switch, and has no seed, SDK override, DRM override,
/// PlayGo chunk-count or working-directory options. Builds run from an unpacked folder; image
/// sources are extracted by the app first, like LibProsperoPkg 1.2.0.
/// </summary>
public sealed class Lpp30Backend : IPackageBackend
{
    public const string BackendId = "lpp30";

    public string Id => BackendId;

    public string DisplayName => "LibProsperoPkg 3.0";

    public BackendCapabilities Capabilities { get; } = new(
        BuildFromDirectory: true,
        BuildFromImage: false,
        Validate: true,
        Extract: true,
        SupportsLargeImages: true,
        SupportsSeed: false,
        SupportsCompressionKnobs: true,
        SupportsRightSprxToggle: false,
        SupportsPlayGoChunks: false,
        SupportsKrakenKnobs: false,
        SupportsSdkOverride: false,
        SupportsDrmOverride: false,
        SupportsFakeSignToggle: false);

    public Task<SonyDebugPackageBuildResult> BuildFromDirectoryAsync(string sourceDirectory, string outputPath,
        SonyDebugPackageBuildOptions options, IProgress<SonyDebugPackageProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => BuildFromDirectory(sourceDirectory, outputPath, options, progress, cancellationToken),
            cancellationToken);

    public Task<SonyDebugPackageBuildResult> BuildFromImageAsync(string imagePath, string outputPath,
        SonyDebugPackageBuildOptions options, IProgress<SonyDebugPackageProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        throw new BackendNotSupportedException(BackendId,
            "LibProsperoPkg 3.0 cannot build a package from an image source. " +
            "The app extracts the image to a folder first, or use ProsperoPkgTool.");

    public SonyDebugPackageValidationResult Validate(string packagePath,
        string passcode = SonyDebugPackageCredentials.DefaultPasscode)
    {
        (bool valid, string message) = LibProsperoPkg30.Validate(packagePath);
        return new SonyDebugPackageValidationResult
        {
            IsValid = valid,
            Message = message,
            IndexedFiles = 0,
            PackageSize = File.Exists(packagePath) ? new FileInfo(packagePath).Length : 0,
        };
    }

    public Task<SonyPackageExtractResult> ExtractAsync(string packagePath, string destination,
        string passcode = SonyDebugPackageCredentials.DefaultPasscode,
        IProgress<SonyPackageExtractProgress>? progress = null, CancellationToken cancellationToken = default,
        string? referencePackagePath = null)
    {
        if (!string.IsNullOrWhiteSpace(referencePackagePath))
            throw new BackendNotSupportedException(BackendId,
                "LibProsperoPkg 3.0 cannot extract a patch package; use the ProsperoPkgTool backend with its base package.");
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            IProgress<long>? bytesProgress = progress is null ? null : new ExtractProgress(progress);
            int files = LibProsperoPkg30.Extract(packagePath, destination, passcode,
                null, bytesProgress, cancellationToken);
            long bytes = Directory.Exists(destination)
                ? Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories)
                    .Sum(file => new FileInfo(file).Length)
                : 0;
            return new SonyPackageExtractResult
            {
                Destination = Path.GetFullPath(destination),
                FileCount = files,
                ExtractedBytes = bytes,
            };
        }, cancellationToken);
    }

    private static SonyDebugPackageBuildResult BuildFromDirectory(string sourceDirectory, string outputPath,
        SonyDebugPackageBuildOptions options, IProgress<SonyDebugPackageProgress>? progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string source = Path.GetFullPath(sourceDirectory);
        string destination = Path.GetFullPath(outputPath);
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException(source);

        SonyDebugPackageCredentials credentials =
            SonyDebugPackageCredentials.Create(options.ContentId, options.Passcode);
        ValidatePasscode(credentials.Passcode);

        progress?.Report(new SonyDebugPackageProgress(
            "Reading source folder", 0, 0, Path.GetFileName(source)));
        (long sourceBytes, int sourceFiles) = MeasureTree(source, progress, cancellationToken);

        progress?.Report(new SonyDebugPackageProgress("Inner image", 0, 0, Path.GetFileName(source)));
        string? outputDirectory = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(outputDirectory)) Directory.CreateDirectory(outputDirectory);

        var bridge = new Lpp30ProgressBridge(progress);
        string produced = LibProsperoPkg30.Build(new LibProsperoPkg30BuildRequest
        {
            SourceFolder = source,
            OutputPath = destination,
            ContentId = credentials.ContentId,
            Passcode = credentials.Passcode,
            Compress = options.Compression != Ps5InnerCompression.Stored,
            Log = message =>
            {
                options.Log?.Invoke(message);
                bridge.OnLog(message);
            },
            Progress = bridge,
            CancellationToken = cancellationToken,
        });

        if (!string.Equals(Path.GetFullPath(produced), destination, StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(destination)) File.Delete(destination);
            File.Move(produced, destination);
        }

        return new SonyDebugPackageBuildResult
        {
            OutputPath = destination,
            ContentId = credentials.ContentId,
            KeyFingerprint = credentials.Fingerprint,
            PackageSize = new FileInfo(destination).Length,
            SourceBytes = sourceBytes,
            SourceFiles = sourceFiles,
            UsesDefaultPasscode = credentials.UsesDefaultPasscode,
        };
    }

    private static void ValidatePasscode(string passcode)
    {
        foreach (char value in passcode)
        {
            if (!char.IsAsciiLetterOrDigit(value) && value is not ('-' or '_'))
                throw new ArgumentException(
                    "LibProsperoPkg 3.0 passcodes can only use ASCII letters, digits, '-' and '_'.");
        }
    }

    private static (long Bytes, int Files) MeasureTree(string root,
        IProgress<SonyDebugPackageProgress>? progress, CancellationToken cancellationToken = default)
    {
        long bytes = 0;
        int files = 0;
        foreach (string path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            bytes += new FileInfo(path).Length;
            files++;
            if ((files & 2047) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new SonyDebugPackageProgress(
                    "Reading source folder", files, 0, $"{files:N0} files scanned"));
            }
        }
        progress?.Report(new SonyDebugPackageProgress(
            "Reading source folder", files, 0, $"{files:N0} files scanned"));
        return (bytes, files);
    }

    private sealed class ExtractProgress(IProgress<SonyPackageExtractProgress> sink) : IProgress<long>
    {
        public void Report(long value) =>
            sink.Report(new SonyPackageExtractProgress(value, 0, string.Empty));
    }

    /// <summary>
    /// Turns LibProsperoPkg 3.0's log lines and 0..1 progress into state/percent progress reports
    /// matching the task plan's stage keywords.
    /// </summary>
    private sealed class Lpp30ProgressBridge(IProgress<SonyDebugPackageProgress>? sink) : IProgress<double>
    {
        private string _stage = "Inner image";
        private int _percent = -1;
        private double _fraction;

        public void OnLog(string message)
        {
            if (string.IsNullOrEmpty(message) || sink is null) return;
            string? stage = null;
            if (message.Contains("Writing the container", StringComparison.OrdinalIgnoreCase)) stage = "CNT";
            else if (message.Contains("Checking the package", StringComparison.OrdinalIgnoreCase)) stage = "Finalize";
            else if (message.Contains("Packed", StringComparison.OrdinalIgnoreCase)) stage = "Inner image";
            if (stage is null || string.Equals(stage, _stage, StringComparison.Ordinal)) return;
            _stage = stage;
            _percent = -1;
            Emit();
        }

        public void Report(double value)
        {
            _fraction = value;
            Emit();
        }

        private void Emit()
        {
            if (sink is null) return;
            int percent = Math.Clamp((int)Math.Round(_fraction * 100), 0, 100);
            if (percent == _percent) return;
            _percent = percent;
            sink.Report(new SonyDebugPackageProgress(_stage, percent, 100, string.Empty));
        }
    }
}

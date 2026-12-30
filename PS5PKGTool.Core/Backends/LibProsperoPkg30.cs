using System.Reflection;
using System.Runtime.Loader;

namespace PS5PKGTool.Core.Backends;

/// <summary>Inputs for a LibProsperoPkg 3.0 directory build.</summary>
internal sealed class LibProsperoPkg30BuildRequest
{
    public required string SourceFolder { get; init; }
    public required string OutputPath { get; init; }
    public required string ContentId { get; init; }
    public required string Passcode { get; init; }
    /// <summary>Packs the inner image blocks; LibProsperoPkg 3.0's only compression switch.</summary>
    public bool Compress { get; init; } = true;
    public Action<string>? Log { get; init; }
    public IProgress<double>? Progress { get; init; }
    public CancellationToken CancellationToken { get; init; }
}

/// <summary>
/// Loads the vendored LibProsperoPkg 3.0 (release tag v3.0) in an isolated
/// <see cref="AssemblyLoadContext"/> and calls it by reflection. Isolation is required because the
/// older fpkg-gui 0.6.12 build in LibProsperoPkg12 shares the LibProsperoPkg assembly name. A
/// missing type, method or option throws instead of being silently skipped.
/// </summary>
internal static class LibProsperoPkg30
{
    private static readonly Lazy<Api?> Shared = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>True when the vendored 3.0 payload is present and loadable.</summary>
    public static bool Available => Shared.Value is not null;

    private static string Folder => Path.Combine(AppContext.BaseDirectory, "LibProsperoPkg30");

    /// <summary>Builds a package from a folder and returns the produced package path.</summary>
    public static string Build(LibProsperoPkg30BuildRequest request)
    {
        Api api = Shared.Value ?? throw NotInstalled();
        object options = Activator.CreateInstance(api.OptionsType) ?? throw NotInstalled();

        SetRequired(options, "Mode", Enum.Parse(api.ModeType, "Application"));
        SetRequired(options, "OutputFormat", Enum.Parse(api.FormatType, "DebugImage"));
        SetRequired(options, "SourceFolder", request.SourceFolder);
        SetRequired(options, "OutputPath", request.OutputPath);
        SetRequired(options, "ContentId", request.ContentId);
        SetRequired(options, "Passcode", request.Passcode);
        SetRequired(options, "Compress", request.Compress);

        Action<string> log = message => request.Log?.Invoke(message);
        object? result;
        try
        {
            result = api.BuildMethod.Invoke(null,
                [options, log, request.Progress, request.CancellationToken])
                ?? throw new InvalidOperationException("LibProsperoPkg 3.0 returned no build result.");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            // Unwrap reflection so callers see the library's real failure.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
        return (string?)result.GetType().GetProperty("OutputPath")?.GetValue(result)
            ?? throw new InvalidOperationException("LibProsperoPkg 3.0 returned no output path.");
    }

    /// <summary>Checks the package headers, param.json and license with LibProsperoPkg 3.0.</summary>
    public static (bool Valid, string Message) Validate(string packagePath)
    {
        if (Shared.Value is not { } api)
            return (false, NotInstalled().Message);
        try
        {
            object report = api.ValidateMethod.Invoke(null, [packagePath, null])
                ?? throw new InvalidOperationException("LibProsperoPkg 3.0 returned no validation report.");
            bool accepted = (bool)(report.GetType().GetProperty("Accepted")?.GetValue(report) ?? false);
            bool warnings = (bool)(report.GetType().GetProperty("HasWarnings")?.GetValue(report) ?? false);
            if (accepted)
            {
                return (true,
                    "LibProsperoPkg 3.0 accepted the package headers, param.json and license" +
                    (warnings ? " (with warnings)." : "."));
            }
            string failures = DescribeFailedChecks(report);
            return (false, "LibProsperoPkg 3.0 rejected the package" +
                (failures.Length > 0 ? ": " + failures : "."));
        }
        catch (TargetInvocationException ex)
        {
            return (false, ex.InnerException?.Message ?? ex.Message);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>Extracts a package's inner filesystem with LibProsperoPkg 3.0 and returns the file count.</summary>
    public static int Extract(string packagePath, string outputDirectory, string passcode,
        Action<string>? log, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        Api api = Shared.Value ?? throw NotInstalled();
        try
        {
            object key = api.FromPasscodeMethod.Invoke(null, [passcode])
                ?? throw new InvalidOperationException("LibProsperoPkg 3.0 returned no extraction key.");
            object options = Activator.CreateInstance(api.ExtractionOptionsType)
                ?? throw new InvalidOperationException("LibProsperoPkg 3.0 returned no extraction options.");
            SetRequired(options, "ExtractSystemFiles", true);
            Action<string> logger = message => log?.Invoke(message);
            api.ExtractMethod.Invoke(null,
                [packagePath, outputDirectory, key, options, logger, progress, cancellationToken]);
            return Directory.Exists(outputDirectory)
                ? Directory.EnumerateFiles(outputDirectory, "*", SearchOption.AllDirectories).Count()
                : 0;
        }
        catch (TargetInvocationException ex)
        {
            throw ex.InnerException ?? ex;
        }
    }

    private static string DescribeFailedChecks(object report)
    {
        if (report.GetType().GetProperty("Checks")?.GetValue(report) is not System.Collections.IEnumerable checks)
            return string.Empty;
        var failures = new List<string>();
        foreach (object? check in checks)
        {
            if (check is null) continue;
            object? status = check.GetType().GetProperty("Status")?.GetValue(check);
            if (!string.Equals(status?.ToString(), "Fail", StringComparison.Ordinal)) continue;
            string name = check.GetType().GetProperty("Name")?.GetValue(check)?.ToString() ?? "?";
            string detail = check.GetType().GetProperty("Detail")?.GetValue(check)?.ToString() ?? string.Empty;
            failures.Add(name + ": " + detail);
        }
        return string.Join("; ", failures);
    }

    private static void SetRequired(object target, string property, object? value)
    {
        if (value is null)
            throw new InvalidOperationException("LibProsperoPkg 3.0 option " + property + " has no value.");
        PropertyInfo info = target.GetType().GetProperty(property)
            ?? throw new MissingMemberException(target.GetType().Name, property);
        info.SetValue(target, value);
    }

    private static BackendNotSupportedException NotInstalled() =>
        new(Lpp30Backend.BackendId,
            "The vendored LibProsperoPkg 3.0 payload (LibProsperoPkg30) is missing from the application folder.");

    private static Api? Load()
    {
        try
        {
            string folder = Folder;
            string library = Path.Combine(folder, "LibProsperoPkg.dll");
            if (!File.Exists(library))
                return null;

            var context = new IsolatedLoadContext(folder);
            Assembly assembly = context.LoadFromAssemblyPath(library);

            return new Api
            {
                OptionsType = Require(assembly, "LibProsperoPkg.ProsperoBuildOptions"),
                ModeType = Require(assembly, "LibProsperoPkg.ProsperoPackageMode"),
                FormatType = Require(assembly, "LibProsperoPkg.ProsperoOutputFormat"),
                BuildMethod = Require(assembly, "LibProsperoPkg.ProsperoPackageBuilder")
                    .GetMethod("Build",
                    [
                        Require(assembly, "LibProsperoPkg.ProsperoBuildOptions"),
                        typeof(Action<string>), typeof(IProgress<double>), typeof(CancellationToken)
                    ])
                    ?? throw new MissingMethodException("ProsperoPackageBuilder.Build"),
                ValidateMethod = Require(assembly, "LibProsperoPkg.PKG.ProsperoPkgValidator")
                    .GetMethod("Validate", [typeof(string), typeof(string)])
                    ?? throw new MissingMethodException("ProsperoPkgValidator.Validate"),
                ExtractMethod = Require(assembly, "LibProsperoPkg.PKG.ProsperoPackageExtractor")
                    .GetMethod("Extract",
                    [
                        typeof(string), typeof(string),
                        Require(assembly, "LibProsperoPkg.PKG.ProsperoExtractionKey"),
                        Require(assembly, "LibProsperoPkg.PKG.ProsperoExtractionOptions"),
                        typeof(Action<string>), typeof(IProgress<long>), typeof(CancellationToken)
                    ])
                    ?? throw new MissingMethodException("ProsperoPackageExtractor.Extract"),
                ExtractionOptionsType = Require(assembly, "LibProsperoPkg.PKG.ProsperoExtractionOptions"),
                FromPasscodeMethod = Require(assembly, "LibProsperoPkg.PKG.ProsperoExtractionKey")
                    .GetMethod("FromPasscode", [typeof(string)])
                    ?? throw new MissingMethodException("ProsperoExtractionKey.FromPasscode"),
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static Type Require(Assembly assembly, string typeName) =>
        assembly.GetType(typeName, throwOnError: true)
        ?? throw new TypeLoadException(typeName);

    private sealed class Api
    {
        public required Type OptionsType { get; init; }
        public required Type ModeType { get; init; }
        public required Type FormatType { get; init; }
        public required MethodInfo BuildMethod { get; init; }
        public required MethodInfo ValidateMethod { get; init; }
        public required MethodInfo ExtractMethod { get; init; }
        public required Type ExtractionOptionsType { get; init; }
        public required MethodInfo FromPasscodeMethod { get; init; }
    }

    private sealed class IsolatedLoadContext(string folder) : AssemblyLoadContext("LibProsperoPkg30")
    {
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            string path = Path.Combine(folder, assemblyName.Name + ".dll");
            return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            string plainName = unmanagedDllName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? unmanagedDllName[..^4]
                : unmanagedDllName;
            foreach (string candidate in new[]
            {
                Path.Combine(folder, plainName + ".dll"),
                Path.Combine(folder, "runtimes", "win-x64", "native", plainName + ".dll"),
            })
            {
                if (File.Exists(candidate))
                    return LoadUnmanagedDllFromPath(candidate);
            }
            return IntPtr.Zero;
        }
    }
}

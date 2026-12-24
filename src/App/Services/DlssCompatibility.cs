using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using IPhoneMirror.App.Updater;

namespace IPhoneMirror.App.Services;

// User-supplied optional package. Never probe the application directory for proxies.
internal sealed class DlssCompatibility
{
    internal const string ReleasePage = "https://github.com/sdli1995/dlssg_for_sm86/releases/tag/0.4.3-bugfix2";
    private const string Digest = "032735c063d372d52961ca4583d449fa2f800be74d5d6373da3ee9b574bc0860";
    private const long ArchiveBytes = 145644848;
    internal static DlssCompatibility Default { get; } =
        new(Path.Combine(UpdateSettingsStore.UserDataDirectory, "Components", "DlssMfg"));
    private readonly string Root;
    private readonly string Package;
    private readonly string Consent;
    private readonly bool _enabledAtStartup;

    internal DlssCompatibility(string root)
    {
        Root = root;
        Package = Path.Combine(root, Digest + ".zip");
        Consent = Path.Combine(root, Digest + ".enabled");
        _enabledAtStartup = Enabled;
    }

    private static readonly string[] Files =
    [
        "THIRD_PARTY_NOTICES.txt",
        "version.dll",
        "dlssg_sm86/backend/sm86_backend.dll",
        "dlssg_sm86/kernels/fg_kernels.dll",
        "dlssg_sm86/runtime/nvngx_dlssg.dll"
    ];

    // Do not import arbitrary paths or executable overrides from an INI.
    private const string Configuration = """
        [General]
        Enabled=1
        [FrameGeneration]
        Engine=DLSS
        MaxGeneratedFrames=5
        [DLSSG]
        Optimized=1
        Mode=Quality
        Preset=A
        [Runtime]
        Mode=Bundled
        [Logging]
        Level=0
        """;

    internal bool Installed => File.Exists(Package);
    internal bool Enabled => File.Exists(Consent);
    internal static bool Loaded => _proxy != IntPtr.Zero;
    private static IntPtr _proxy;
    private static FileStream? _sessionLock;
    private static readonly object Gate = new();

    private void CleanOldSessions()
    {
        if (!Directory.Exists(Root)) return;
        ComponentCache.EnsureNoLinks(Root);
        foreach (var directory in Directory.EnumerateDirectories(Root, "run-*"))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory)[4..], "N", out _)) continue;
            try
            {
                ComponentCache.EnsureNoLinks(directory);
                using (new FileStream(Path.Combine(directory, ".session"), FileMode.Open,
                    FileAccess.ReadWrite, FileShare.None)) { }
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException) { } // Another instance may still own this session.
            catch (UnauthorizedAccessException) { }
        }
    }

    internal void SetEnabled(bool enabled)
    {
        ComponentCache.EnsureNoLinks(Root);
        if (!enabled)
        {
            if (Directory.Exists(Root)) File.Delete(Consent);
            return;
        }
        if (!Installed) throw new FileNotFoundException();
        using var marker = new FileStream(Consent, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }

    private static void Verify(Stream input)
    {
        if (input.Length != ArchiveBytes ||
            !Digest.Equals(Convert.ToHexString(SHA256.HashData(input)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected DLSS compatibility archive.");
        input.Position = 0;
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        foreach (var name in Files)
            if (zip.GetEntry(name) is not { Length: > 0 and <= 268435456 })
                throw new InvalidDataException("Missing compatibility component.");
    }

    internal async Task ImportAsync(string path, CancellationToken token)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length != ArchiveBytes) throw new InvalidDataException();
        await using var cacheLock = await ComponentCache.AcquireCacheLockAsync(Root, token);
        var temporary = Path.Combine(Root, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                await input.CopyToAsync(output, token);
                output.Position = 0;
                Verify(output);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, Package, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    // Called on the component worker before the first NGX probe. Keep the
    // module referenced for the process lifetime, including during teardown.
    internal void LoadIfEnabled()
    {
        lock (Gate)
        {
            if (Loaded || !Directory.Exists(Root)) return;
            CleanOldSessions();
            if (!_enabledAtStartup || !Enabled) return;
            ComponentCache.EnsureNoLinks(Root);
            if ((File.GetAttributes(Package) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException();
            using var input = new FileStream(Package, FileMode.Open, FileAccess.Read, FileShare.Read);
            Verify(input);
            input.Position = 0;
            using var zip = new ZipArchive(input, ZipArchiveMode.Read);
            // Extract only known entries into a fresh directory. Cached DLLs,
            // modified settings and JIT output must never be reused as inputs.
            var session = Path.Combine(Root, "run-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(session);
            _sessionLock?.Dispose();
            _sessionLock = new FileStream(Path.Combine(session, ".session"), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None);
            foreach (var name in Files)
            {
                var target = Path.Combine(session, name);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                zip.GetEntry(name)!.ExtractToFile(target);
            }
            File.WriteAllText(Path.Combine(session, "dlssg_sm86.ini"), Configuration);
            _proxy = NativeLibrary.Load(Path.Combine(session, "version.dll"),
                typeof(DlssCompatibility).Assembly, DllImportSearchPath.UseDllDirectoryForDependencies |
                DllImportSearchPath.System32);
        }
    }
}

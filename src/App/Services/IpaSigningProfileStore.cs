using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IPhoneMirror.App.Services.Automation;

namespace IPhoneMirror.App.Services;

internal sealed record IpaSigningAttachment(string Name, byte[] Content)
{
    internal static IpaSigningAttachment Import(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length is <= 0 or > 8 * 1024 * 1024)
            throw new AutomationException("IPA_PROFILE_INVALID", "");
        var content = new byte[(int)input.Length];
        input.ReadExactly(content);
        return new(Path.GetFileName(path), content);
    }
}

internal sealed record IpaSigningProfile(
    Guid Id, string DeviceId, string DeviceName, string Name, string Mode, bool IsDefault,
    string Email, string AnisetteServer, IpaSigningAttachment? Certificate, IpaSigningAttachment? PrivateKey,
    string CertificatePassword, IpaSigningAttachment[] Profiles, string BundleId, bool RemoveExtensions)
{
    public Guid Revision { get; init; }

    internal string ModeResource => Mode switch
    {
        "apple_id" => "IpaModeAppleId",
        "p12" => "IpaModeP12",
        "pem" => "IpaModePem",
        _ => "IpaModeExisting",
    };

    internal static bool CanBind(string? udid) =>
        udid is not null && AppleDeviceIdentity.Key(udid) is { Length: 24 or 40 } key && key.All(char.IsAsciiHexDigit);

    internal bool IsFor(string udid) => AppleDeviceIdentity.Matches(DeviceId, udid);

    internal IpaSigningFiles StageFiles() => new(this);
}

internal sealed class IpaSigningFiles : IDisposable
{
    private readonly DirectoryInfo? _directory;
    private readonly string _certificate = "", _privateKey = "";
    private readonly string[] _profiles = [];
    private readonly IpaSigningProfile _profile;

    internal IpaSigningFiles(IpaSigningProfile profile)
    {
        _profile = profile;
        if (profile.Mode == "apple_id") return;
        _directory = Directory.CreateTempSubdirectory("Mirract-signing-");
        try
        {
            _certificate = Write(profile.Certificate, "identity");
            _privateKey = Write(profile.PrivateKey, "key");
            _profiles = profile.Profiles.Select((file, index) => Write(file, $"profile-{index}")).ToArray();
        }
        catch { Dispose(); throw; }
    }

    private string Write(IpaSigningAttachment? file, string name)
    {
        if (file is null) return "";
        var path = Path.Combine(_directory!.FullName, name + Path.GetExtension(file.Name));
        var contents = ProtectedData.Protect(file.Content, null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(path, contents);
        return path;
    }

    internal object Request(string action, string? path = null) => new
    {
        action, path, mode = _profile.Mode, udid = AppleDeviceIdentity.Format(_profile.DeviceId),
        deviceName = _profile.DeviceName, email = _profile.Email, anisetteServer = _profile.AnisetteServer,
        certificate = _certificate, privateKey = _privateKey, certificatePassword = _profile.CertificatePassword,
        protectedFiles = true,
        profiles = _profiles, bundleId = _profile.BundleId, removeExtensions = _profile.RemoveExtensions,
    };

    public void Dispose()
    {
        try { _directory?.Delete(recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

internal sealed class IpaSigningProfileStore
{
    private static readonly byte[] Purpose = Encoding.UTF8.GetBytes("Mirract.IpaSigningProfiles.v1");
    private readonly string _path;
    private readonly string _mutexName;

    internal IpaSigningProfileStore(string? path = null)
    {
        _path = Path.GetFullPath(path ?? Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "iPhoneMirror", "ipa-signing-profiles.bin"));
        _mutexName = @"Local\Mirract.IpaSigning." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            _path.ToUpperInvariant())));
    }

    internal IpaSigningProfile[] Load()
    {
        byte[] encrypted;
        try
        {
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            encrypted = new byte[checked((int)file.Length)];
            file.ReadExactly(encrypted);
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        var json = ProtectedData.Unprotect(encrypted, Purpose, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<IpaSigningProfile[]>(json) ?? throw new InvalidDataException(); }
        finally { CryptographicOperations.ZeroMemory(json); }
    }

    internal void Save(IpaSigningProfile profile) => Update(profiles =>
    {
        var existing = profiles.FirstOrDefault(item => item.Id == profile.Id);
        if (!IpaSigningProfile.CanBind(profile.DeviceId) || (existing is not null && !existing.IsFor(profile.DeviceId)))
            throw new AutomationException("IPA_PROFILE_DEVICE_MISMATCH", "");
        var replacement = profiles.Where(item => item.Id != profile.Id).Select(item =>
            profile.IsDefault && item.IsDefault && item.IsFor(profile.DeviceId) ? item with { IsDefault = false } : item);
        return [.. replacement, profile with { Revision = Guid.NewGuid() }];
    });

    internal void Remove(IpaSigningProfile profile) =>
        Update(profiles => profiles.Where(item => item.Id != profile.Id).ToArray());

    private void Update(Func<IpaSigningProfile[], IpaSigningProfile[]> change)
    {
        using var mutex = new Mutex(false, _mutexName);
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(3))) throw new IOException();
        }
        catch (AbandonedMutexException) { }
        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(change(Load()));
            byte[] encrypted;
            try { encrypted = ProtectedData.Protect(json, Purpose, DataProtectionScope.CurrentUser); }
            finally { CryptographicOperations.ZeroMemory(json); }
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, encrypted);
                File.Move(temporary, _path, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
        finally { mutex.ReleaseMutex(); }
    }
}

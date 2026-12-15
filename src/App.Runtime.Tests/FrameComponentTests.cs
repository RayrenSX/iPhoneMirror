using System.IO;
using System.Net.Http;
using IPhoneMirror.App.Interop;
using IPhoneMirror.App.Services;
using IPhoneMirror.App.Updater;

internal static partial class ComponentDownloadNetworkTests
{
    internal static async Task RunPublicFramesAsync(string output, bool mirrors)
    {
        var package = FrameComponents.Package;
        var root = Path.GetFullPath(Path.Combine(output, Guid.NewGuid().ToString("N")));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        using var client = new GitHubReleaseClient(downloadRoot: Path.Combine(root, "Downloads"));
        long bytes = 0;
        var progress = new ProgressSink(value =>
        {
            long old = Interlocked.Exchange(ref bytes, value.BytesReceived);
            if (value.BytesReceived / 10485760 != old / 10485760)
                Console.WriteLine($"{value.BytesReceived} of {package.Size} bytes");
        });
        Console.WriteLine($"Public install mirrors={mirrors} empty={!Directory.Exists(root)} {package.Url}");
        var path = await FrameComponents.InstallAsync(root, null, client, mirrors, progress,
            () => Console.WriteLine($"Checking {bytes} downloaded bytes"), timeout.Token);
        Check(bytes == package.Size && FrameComponents.FindInstalled(root) == path, "No verified public download.");
        using var http = new HttpClient(new OfflineHandler());
        using var offline = new GitHubReleaseClient(http, Path.Combine(root, "Downloads"));
        Check(await FrameComponents.InstallAsync(root, null, offline, mirrors, progress,
            () => throw new Exception("Unexpected second extraction"), timeout.Token) == path, "Offline reuse failed.");
        Console.WriteLine($"PASS mirrors={mirrors}, {package.Files.Length} files verified, offline reuse {path}");
    }

    internal static async Task RunFramesAsync(string archive, string output)
    {
        var root = Path.GetFullPath(Path.Combine(output, Guid.NewGuid().ToString("N")));
        var package = FrameComponents.Package;
        await using var server = new DownloadServer(await File.ReadAllBytesAsync(archive));
        using var http = server.CreateClient(false);
        using var client = new GitHubReleaseClient(http, Path.Combine(root, "Downloads"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var progress = new ProgressSink(_ => { });
        Task<string> Install(GitHubReleaseClient source, string? local = null) =>
            FrameComponents.InstallAsync(root, local, source, false, progress, () => { }, timeout.Token);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            await FrameComponents.InstallAsync(root, null, client, false, progress, () => { }, cancelled.Token);
            throw new Exception("Cancelled install succeeded.");
        }
        catch (OperationCanceledException) { }
        Check(server.Requests == 0, "Cancelled request reached the server.");
        server.Corrupt = true;
        try { await Install(client); throw new Exception("Corrupt ZIP accepted."); }
        catch (InvalidDataException) { }
        Check(FrameComponents.FindInstalled(root) is null, "Corrupt archive published.");
        server.Corrupt = false;
        var installed = await Install(client);
        Check(server.Requests > 0 && package.Files.All(file => File.Exists(Path.Combine(installed, file.Path))),
            "Missing downloaded files.");
        using var offline = new HttpClient(new OfflineHandler());
        using var second = new GitHubReleaseClient(offline, Path.Combine(root, "Downloads"));
        Check(await Install(second) == installed, "Upgrade did not reuse the verified cache.");
        var model = Path.Combine(installed, "rife_v4.26.onnx");
        using (var stream = File.OpenWrite(model)) stream.WriteByte(0xff);
        Check(FrameComponents.FindInstalled(root) is null, "Damaged model was accepted.");
        Check(await Install(second, archive) == installed, "Local ZIP repair failed.");
        var adapters = NativeCore.GetPreviewAdapters();
        foreach (var gpu in adapters) _ = NativeCore.GetPreviewAdapterCapabilities(gpu.Key);
        Check(NativeCore.im_set_frame_runtime(installed) == 0, "Native core rejected the verified cache.");
        foreach (var gpu in adapters)
            Console.WriteLine($"{gpu.Name} capabilities after install = {NativeCore.GetPreviewAdapterCapabilities(gpu.Key)}");
        Console.WriteLine($"PASS {package.Files.Length} files, HTTPS download, cancellation, corruption, offline reuse and repair.");
    }
}

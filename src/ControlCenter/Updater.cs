using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ControlCenter;

/// <summary>A published build. The signature covers every other field, so none can be changed or reused for another build.</summary>
public sealed record Update(int Build, long Size, string Sha256, string Signature);

/// <summary>Finds and installs signed builds from GitHub Releases. An installer runs only if the key on the developer's PC signed it.</summary>
public static class Updater
{
    const string Releases = "https://github.com/SpaceJamp/Control-Center/releases";
    public const string SetupName = "ControlCenter-Setup.exe", ManifestName = "update.json";
    const long MaxSize = 300_000_000;

    // The matching private key can't be exported from the PC that packages the app (see package.ps1).
    public static readonly byte[] PublicKey = Convert.FromHexString("45435331200000004360C674FB3EF2114E78C3B3AD1943F33946C6F186F6E146E96FB5C393302197196A024E83E030BF25445143CA90D0A8DF8FC9C4AD9F7965DCB0FA0A2B784AED");

    // Beside the app, where only administrators can write, so another program can't swap the file after it is checked.
    static readonly string Folder = StartWithWindows.InstallFolder + " Update";

    static readonly HttpClient Http = MakeClient();
    public static int CurrentBuild => typeof(Updater).Assembly.GetName().Version!.Build;

    static HttpClient MakeClient()
    {
        // HttpClient never follows a redirect from https to http.
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 16 * 1024 };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ControlCenterNative");
        return client;
    }

    /// <summary>Null when there is nothing newer.</summary>
    public static async Task<Update?> Check()
    {
        using var reply = await Http.GetAsync($"{Releases}/latest/download/{ManifestName}");
        if (reply.StatusCode == HttpStatusCode.NotFound) return null; // Nothing published yet.
        reply.EnsureSuccessStatusCode();
        return Read(await reply.Content.ReadAsStringAsync(), CurrentBuild, PublicKey);
    }

    public static byte[] SignedText(Update u) => Encoding.UTF8.GetBytes($"ControlCenterNative update\n{u.Build}\n{u.Size}\n{u.Sha256}");

    /// <summary>Trusts nothing in the file until its signature has been checked.</summary>
    public static Update? Read(string manifest, int currentBuild, byte[] publicKey)
    {
        try
        {
            var update = JsonSerializer.Deserialize<Update>(manifest);
            if (update is { Sha256: not null, Signature: not null })
            {
                using var key = CngKey.Import(publicKey, CngKeyBlobFormat.EccPublicBlob);
                using var ecdsa = new ECDsaCng(key);
                if (ecdsa.VerifyData(SignedText(update), Convert.FromBase64String(update.Signature), HashAlgorithmName.SHA256))
                    return update.Build > currentBuild && update.Size is > 0 and <= MaxSize ? update : null;
            }
        }
        catch (Exception e) when (e is JsonException or FormatException) { }
        throw new InvalidOperationException("The update isn't signed by this app's developer, so it was refused.");
    }

    public static bool Matches(Stream file, Update update) =>
        file.Length == update.Size && Convert.ToHexString(SHA256.HashData(file)).Equals(update.Sha256, StringComparison.OrdinalIgnoreCase);

    /// <summary>Downloads the installer, checks it and starts it. It then closes this app and opens the new one.</summary>
    public static async Task Install(Update update, bool tray, IProgress<int> progress)
    {
        CleanUp();
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, SetupName);
        await using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            using var reply = await Http.GetAsync($"{Releases}/download/build-{update.Build}/{SetupName}", HttpCompletionOption.ResponseHeadersRead);
            reply.EnsureSuccessStatusCode();
            await using var source = await reply.Content.ReadAsStreamAsync();
            var buffer = new byte[81920];
            for (long done = 0; ;)
            {
                using var stalled = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var count = await source.ReadAsync(buffer, stalled.Token);
                if (count == 0) break;
                if ((done += count) > update.Size) throw new InvalidOperationException("The update is larger than it should be, so it was refused.");
                await target.WriteAsync(buffer.AsMemory(0, count));
                progress.Report((int)(done * 100 / update.Size));
            }
        }
        // Held open from the check until it has started, so it can't be replaced in between.
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!await Task.Run(() => Matches(file, update))) throw new InvalidOperationException("The downloaded update doesn't match its signature, so it was refused.");
        using var setup = Process.Start(new ProcessStartInfo(path, tray ? ["/update", StartWithWindows.TrayArgument] : ["/update"]) { WorkingDirectory = Folder });
    }

    /// <summary>Removes the last download. Fails harmlessly while that installer is still closing.</summary>
    public static void CleanUp()
    {
        try { if (Directory.Exists(Folder)) Directory.Delete(Folder, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Baxy.App;
using NUnit.Framework;

namespace Baxy.Installer.Tests;

/// <summary>
/// ARR2 (P1; VIVR1 on the GTX 1650: the first start read the 5.5 GB of the runtime again, 148 s on a hard disk, to check
/// the hashes the installer had just had in its hands): the installer leaves the hashes of the files it unpacked in the
/// App's store (RuntimeFileHashCache), for the files the registration names. The App's first start does not read them
/// again; a file changed after the install is read again and its new hash is what the App compares.
/// </summary>
[TestFixture]
internal sealed class RuntimeHashSeedTests
{
    private string directory = string.Empty;

    [SetUp]
    public void SetUp()
    {
        directory = Path.Combine(Path.GetTempPath(), "baxy-installer-tests", Path.GetRandomFileName());
        Directory.CreateDirectory(directory);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(directory, recursive: true);

    private static readonly string Model = new('m', 5000);

    private static string Registration() => new JsonObject
    {
        ["schema"] = "baxy-mind-runtime-v1",
        ["python"] = @"python\python.exe",
        ["python_sha256"] = Sha256("python"),
        ["gguf"] = @"models\model.gguf",
        ["gguf_sha256"] = Sha256(Model),
        ["llama_server"] = @"llama\llama-server.exe",
        ["llama_server_sha256"] = Sha256("server"),
        ["renew_tts_dir"] = "voice",
        ["renew_tts_sha256"] = "anything: the App compares it, not the installer",
    }.ToJsonString();

    private async Task<InstallPaths> InstallAsync()
    {
        Dictionary<string, byte[]> assets = [];
        ReleaseArchive release = InstallationTests.Cut("release", InstallationTests.Zip(
            ("app/Baxy.exe", "the app"),
            ("mind-runtime-v1.json", Registration()),
            ("python/python.exe", "python"),
            ("models/model.gguf", Model),
            ("llama/llama-server.exe", "server"),
            ("llama/ggml-cuda.dll", "not checked by the App"),
            ("voice/voice.onnx", "voice")), assets);
        InstallPaths paths = new(Path.Combine(directory, "BAXY-App"));
        using HttpClient http = new(new InstallationTests.Assets(assets));
        await InstallationTests.Make(paths, http, release).RunAsync((_, _, _) => { }, CancellationToken.None);
        return paths;
    }

    [Test]
    public async Task The_first_start_after_an_install_reads_none_of_the_files_the_installer_wrote()
    {
        InstallPaths paths = await InstallAsync();
        List<string> read = [];
        RuntimeFileHashCache app = Store(paths, read);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(Path.Combine(paths.Root, RuntimeFileHashCache.FileName)), Is.True, "the installer left the store");
            Assert.That(app.Sha256(In(paths, "models/model.gguf")), Is.EqualTo(Sha256(Model)));
            Assert.That(app.Sha256(In(paths, "python/python.exe")), Is.EqualTo(Sha256("python")));
            Assert.That(app.Sha256(In(paths, "llama/llama-server.exe")), Is.EqualTo(Sha256("server")));
            Assert.That(app.Sha256(In(paths, "voice/voice.onnx")), Is.EqualTo(Sha256("voice")));
            Assert.That(read, Is.Empty, "nothing the registration names is read again");
        });
    }

    [Test]
    public async Task A_file_changed_after_the_install_is_read_again_and_its_new_hash_is_what_the_app_gets()
    {
        InstallPaths paths = await InstallAsync();
        string model = In(paths, "models/model.gguf");
        string other = new('x', Model.Length);
        await File.WriteAllTextAsync(model, other);  // the same size: only the identity's times say it changed
        List<string> read = [];

        string hash = Store(paths, read).Sha256(model);

        Assert.That(hash, Is.EqualTo(Sha256(other)));
        Assert.That(hash, Is.Not.EqualTo(Sha256(Model)));
        Assert.That(read, Is.EqualTo(new[] { model }));
    }

    [Test]
    public async Task What_the_registration_does_not_name_is_not_in_the_store()
    {
        InstallPaths paths = await InstallAsync();
        List<string> read = [];
        RuntimeFileHashCache app = Store(paths, read);

        app.Sha256(In(paths, "llama/ggml-cuda.dll"));
        app.Sha256(In(paths, "app/Baxy.exe"));

        Assert.That(read, Has.Count.EqualTo(2));
    }

    [Test]
    public void A_file_written_within_the_racy_window_or_changed_since_it_was_hashed_is_not_vouched_for()
    {
        string file = Path.Combine(directory, "model.gguf");
        File.WriteAllText(file, Model);
        RuntimeFileHashCache.WrittenFile written = RuntimeFileHashCache.Written(file)!.Value;
        var store = new RuntimeFileHashCache(Path.Combine(directory, RuntimeFileHashCache.FileName), static _ => "");

        Assert.That(store.Vouch(file, written, Sha256(Model)), Is.False, "written just now");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-1));
        Assert.That(store.Vouch(file, written, Sha256(Model)), Is.False, "its identity is not the one hashed");
        written = RuntimeFileHashCache.Written(file)!.Value;
        Assert.That(store.Vouch(file, written, "not a hash"), Is.False);
        Assert.That(store.Vouch(file, written, Sha256(Model)), Is.True);
    }

    private static RuntimeFileHashCache Store(InstallPaths paths, List<string> read) =>
        RuntimeFileHashCache.ForRegistration(Path.Combine(paths.Root, RuntimeHashSeed.Registration), path =>
        {
            read.Add(path);
            return Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
        });

    private static string In(InstallPaths paths, string name) =>
        Path.GetFullPath(Path.Combine(paths.Root, name.Replace('/', Path.DirectorySeparatorChar)));

    private static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

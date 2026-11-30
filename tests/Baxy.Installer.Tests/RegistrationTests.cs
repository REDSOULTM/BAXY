using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32;
using NUnit.Framework;

namespace Baxy.Installer.Tests;

/// <summary>
/// INS-5: the last step, after BAXY's files are in place. When Windows refuses it, that is its own failure (BAXY is
/// installed), BAXY can already be removed from «Installed apps», and the step can be done again alone. Every place is a
/// temporary folder or a registry key of the test's own.
/// </summary>
[TestFixture]
internal sealed class RegistrationTests
{
    private string directory = string.Empty;
    private string keys = string.Empty;
    private WindowsPlaces places = null!;
    private InstallPaths paths = null!;
    private readonly List<Process> started = [];

    [SetUp]
    public void SetUp()
    {
        directory = Path.Combine(Path.GetTempPath(), "baxy-installer-tests", Path.GetRandomFileName());
        Directory.CreateDirectory(directory);
        keys = @"Software\BAXY-Installer-Tests\" + Path.GetRandomFileName();
        places = new WindowsPlaces(
            Path.Combine(directory, "Start", "BAXY.lnk"),
            keys + @"\Uninstall\BAXY-App",
            keys + @"\Run",
            Path.Combine(directory, "data"),
            Path.Combine(directory, "other-baxy"));
        Registry.CurrentUser.CreateSubKey(keys + @"\Uninstall").Dispose();
        paths = new InstallPaths(Path.Combine(directory, "BAXY-App"));
        Directory.CreateDirectory(Path.Combine(paths.Root, "app"));
        File.WriteAllText(paths.App, "the app");
    }

    [TearDown]
    public void TearDown()
    {
        foreach (Process process in started)
        {
            try
            {
                process.Kill();
                process.WaitForExit();
            }
            catch (InvalidOperationException)
            {
                // It had already ended.
            }

            process.Dispose();
        }

        started.Clear();
        Registry.CurrentUser.DeleteSubKeyTree(keys, throwOnMissingSubKey: false);
        string parent = Path.GetDirectoryName(keys)!;
        bool empty;
        using (RegistryKey? tests = Registry.CurrentUser.OpenSubKey(parent))
        {
            empty = tests is { SubKeyCount: 0, ValueCount: 0 };
        }

        if (empty)
        {
            Registry.CurrentUser.DeleteSubKey(parent, throwOnMissingSubKey: false);
        }

        // The antivirus may still be reading the ping copy of a test: its folder is deleted after a while.
        for (Stopwatch waited = Stopwatch.StartNew(); ; Thread.Sleep(100))
        {
            try
            {
                Directory.Delete(directory, recursive: true);
                return;
            }
            catch (Exception held) when (held is IOException or UnauthorizedAccessException && waited.Elapsed < TimeSpan.FromSeconds(15))
            {
            }
        }
    }

    [Test]
    public void A_shortcut_Windows_refuses_is_a_registration_that_failed_with_BAXY_already_removable()
    {
        // The Start-menu folder cannot hold the shortcut: a file has its name.
        File.WriteAllText(Path.GetDirectoryName(places.Link)!, "not a folder");

        Assert.That(
            () => WindowsIntegration.Register(paths, "9.9.9", 1000, places),
            Throws.InstanceOf<NotRegisteredException>());

        Assert.That(WindowsIntegration.RegisteredRoot(places), Is.EqualTo(paths.Root), "the entry of «Installed apps»");
        Assert.That(File.Exists(Path.Combine(paths.Root, WindowsIntegration.InstallerName)), Is.True, "what that entry runs");
    }

    [Test]
    public void The_step_alone_finishes_once_Windows_lets_it()
    {
        string start = Path.GetDirectoryName(places.Link)!;
        File.WriteAllText(start, "not a folder");
        Assert.That(
            () => WindowsIntegration.Register(paths, "9.9.9", 1000, places),
            Throws.InstanceOf<NotRegisteredException>());
        File.Delete(start);
        Directory.CreateDirectory(start);

        WindowsIntegration.Register(paths, "9.9.9", 1000, places);

        Assert.That(File.Exists(places.Link), Is.True);
        Assert.That(File.ReadAllText(paths.App), Is.EqualTo("the app"), "BAXY's files are not touched again");
    }

    /// <summary>
    /// INS3 (SES2, 1.5.6): the browser opened the installer from a temporary folder of its own and cleared that folder
    /// while BAXY downloaded (Windows lets the folder of a running exe be moved, not deleted); at the last step the copy
    /// that uninstalls was read from the path it no longer had, and BAXY was left with neither its entry nor its
    /// shortcut, «try again» failing the same way each time.
    /// </summary>
    [Test]
    public void An_installer_whose_folder_was_moved_away_while_it_ran_still_registers_BAXY()
    {
        OwnInstaller own = OwnInstaller.At(Running(out string folder));
        WindowsPlaces running = places with { Installer = own };
        Directory.CreateDirectory(Path.GetDirectoryName(places.Link)!);
        Cleared(folder);

        WindowsIntegration.Register(paths, "9.9.9", 1000, running);

        Assert.That(WindowsIntegration.RegisteredRoot(places), Is.EqualTo(paths.Root), "the entry of «Installed apps»");
        Assert.That(File.Exists(places.Link), Is.True, "the Start-menu shortcut");
        Assert.That(File.ReadAllBytes(Path.Combine(paths.Root, WindowsIntegration.InstallerName)), Is.EqualTo(File.ReadAllBytes(Original)));
    }

    /// <summary>
    /// INS3: the copy that uninstalls is refused (here a folder has its name): the shortcut is made all the same, the
    /// entry is not (it would offer an uninstall with nothing to run), and the failure names what is missing. «Try
    /// again» then finishes, with the installer's own folder already moved away.
    /// </summary>
    [Test]
    public void An_uninstaller_refused_leaves_the_shortcut_says_the_entry_is_missing_and_try_again_finishes()
    {
        OwnInstaller own = OwnInstaller.At(Running(out string folder));
        WindowsPlaces running = places with { Installer = own };
        Directory.CreateDirectory(Path.GetDirectoryName(places.Link)!);
        string uninstaller = Path.Combine(paths.Root, WindowsIntegration.InstallerName);
        Directory.CreateDirectory(uninstaller);

        NotRegisteredException refused = Assert.Throws<NotRegisteredException>(
            () => WindowsIntegration.Register(paths, "9.9.9", 1000, running))!;

        Assert.That(refused.Missing, Is.EqualTo(RegistrationParts.Entry));
        Assert.That(File.Exists(places.Link), Is.True, "the Start-menu shortcut does not wait for the uninstaller");
        Assert.That(WindowsIntegration.RegisteredRoot(places), Is.Null, "no entry whose uninstall has nothing to run");

        Directory.Delete(uninstaller);
        Cleared(folder);
        WindowsIntegration.Register(paths, "9.9.9", 1000, running);

        Assert.That(WindowsIntegration.RegisteredRoot(places), Is.EqualTo(paths.Root));
        Assert.That(File.ReadAllBytes(uninstaller), Is.EqualTo(File.ReadAllBytes(Original)));
    }

    /// <summary>
    /// INS3, review RVT4 (I1): a real update. BAXY 1.0.0 is installed and registered; the update swaps its folder (the new
    /// one holds only the release's files) and its new copy that uninstalls is refused. The entry keeps an uninstaller
    /// that is there to run (the one 1.0.0 had, carried into the new folder), and the failure names that copy alone.
    /// </summary>
    [Test]
    public async Task An_update_whose_new_uninstaller_is_refused_keeps_the_entry_with_the_one_it_had()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(places.Link)!);
        string had = Path.Combine(directory, "the-one-it-had.exe");
        File.Copy(Original, had);
        WindowsIntegration.Register(paths, "1.0.0", 1000, places with { Installer = OwnInstaller.At(had) });
        string uninstaller = Path.Combine(paths.Root, WindowsIntegration.InstallerName);
        byte[] itHad = File.ReadAllBytes(uninstaller);
        Dictionary<string, byte[]> assets = [];
        ReleaseArchive release = InstallationTests.Cut("release", InstallationTests.Zip(("app/Baxy.exe", "the new app")), assets);
        using (HttpClient http = new(new InstallationTests.Assets(assets)))
        {
            await InstallationTests.Make(paths, http, release).RunAsync((_, _, _) => { }, CancellationToken.None);
        }

        Assert.That(File.ReadAllText(paths.App), Is.EqualTo("the new app"), "the folder was swapped");
        Assert.That(Directory.Exists(paths.Previous), Is.False, "and the one replaced is gone");
        OwnInstaller own = OwnInstaller.At(Running(out _));
        NotRegisteredException refused;
        using (new FileStream(uninstaller, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            refused = Assert.Throws<NotRegisteredException>(
                () => WindowsIntegration.Register(paths, "2.0.0", 1000, places with { Installer = own }))!;
        }

        Assert.That(refused.Missing, Is.EqualTo(RegistrationParts.Uninstaller));
        Assert.That(refused.InstallerGone, Is.False);
        Assert.That(WindowsIntegration.RegisteredRoot(places), Is.EqualTo(paths.Root));
        Assert.That(File.ReadAllBytes(uninstaller), Is.EqualTo(itHad), "what the entry runs is the uninstaller it had");
        Assert.That(File.Exists(places.Link), Is.True);
        Assert.That(File.Exists(uninstaller + ".new"), Is.False, "nothing half copied is left beside it");
    }

    /// <summary>
    /// Review RVT4 (I4): a file id is unique within its volume only. One told on another volume (here, the same file as
    /// if its volume had another serial number, as a drive taken out and another put in at its letter) is not copied by
    /// that number: with its path gone too, nothing is copied and the entry is missing.
    /// </summary>
    [Test]
    public void A_file_with_the_installers_id_on_another_volume_is_not_copied()
    {
        OwnInstaller own = OwnInstaller.At(Running(out string folder)).OnAVolumeWithSerial(0x0123_4567_89AB_CDEF);
        Directory.CreateDirectory(Path.GetDirectoryName(places.Link)!);
        Cleared(folder);

        NotRegisteredException refused = Assert.Throws<NotRegisteredException>(
            () => WindowsIntegration.Register(paths, "9.9.9", 1000, places with { Installer = own }))!;

        Assert.That(refused.Missing, Is.EqualTo(RegistrationParts.Entry));
        Assert.That(File.Exists(Path.Combine(paths.Root, WindowsIntegration.InstallerName)), Is.False);
        Assert.That(WindowsIntegration.RegisteredRoot(places), Is.Null);
    }

    /// <summary>
    /// Review RVT4 (I2): the installer deleted for real (no file has its id, its path names nothing): «try again» cannot
    /// make the copy, and the failure says so; the screen tells to open the installer again, not to try again.
    /// </summary>
    [Test]
    public void An_installer_gone_for_real_is_said_and_the_help_does_not_offer_try_again()
    {
        string gone = Path.Combine(directory, "downloaded", WindowsIntegration.InstallerName);
        Directory.CreateDirectory(Path.GetDirectoryName(gone)!);
        File.Copy(Original, gone);
        OwnInstaller own = OwnInstaller.At(gone);
        File.Delete(gone);
        Directory.CreateDirectory(Path.GetDirectoryName(places.Link)!);

        NotRegisteredException refused = Assert.Throws<NotRegisteredException>(
            () => WindowsIntegration.Register(paths, "9.9.9", 1000, places with { Installer = own }))!;
        NotRegisteredException again = Assert.Throws<NotRegisteredException>(
            () => WindowsIntegration.Register(paths, "9.9.9", 1000, places with { Installer = own }))!;

        Assert.That(refused.Missing, Is.EqualTo(RegistrationParts.Entry));
        Assert.That(refused.InstallerGone, Is.True);
        Assert.That(again.InstallerGone, Is.True, "trying again changes nothing");
        foreach (string language in (string[])["es", "en"])
        {
            Texts texts = Texts.For(language);
            Assert.That(texts.NotRegisteredHelpGone, Is.Not.EqualTo(texts.NotRegisteredHelp));
            Assert.That(texts.NotRegisteredHelpGone, Does.Not.Contain(texts.Retry[..^2]).IgnoreCase, language);
            Assert.That(texts.NotRegisteredHelpGone, Does.Contain("{0}"), "the log is named, as in every help");
        }
    }

    /// <summary>
    /// Review RVT6 (A2): a first install whose first try made the copy that uninstalls and was refused another part; the
    /// installer is gone for real by the second try. The copy this process made is in its place, so nothing is missing:
    /// the step ends, instead of «a step is missing» with a help that sends the person to open the installer again.
    /// </summary>
    [Test]
    public void A_try_again_with_the_copy_already_made_lacks_nothing_though_the_installer_is_gone()
    {
        string downloaded = Path.Combine(directory, "downloaded", WindowsIntegration.InstallerName);
        Directory.CreateDirectory(Path.GetDirectoryName(downloaded)!);
        File.Copy(Original, downloaded);
        WindowsPlaces mine = places with { Installer = OwnInstaller.At(downloaded) };
        string start = Path.GetDirectoryName(places.Link)!;
        string uninstaller = Path.Combine(paths.Root, WindowsIntegration.InstallerName);
        File.WriteAllText(start, "not a folder");

        NotRegisteredException first = Assert.Throws<NotRegisteredException>(
            () => WindowsIntegration.Register(paths, "9.9.9", 1000, mine))!;

        Assert.That(first.Missing, Is.EqualTo(RegistrationParts.Shortcut));
        Assert.That(File.Exists(uninstaller), Is.True, "the first try made the copy");

        File.Delete(start);
        Directory.CreateDirectory(start);
        File.Delete(downloaded);
        Assert.DoesNotThrow(() => WindowsIntegration.Register(paths, "9.9.9", 1000, mine));

        Assert.That(File.ReadAllBytes(uninstaller), Is.EqualTo(File.ReadAllBytes(Original)));
        Assert.That(ShellLink.Target(places.Link), Is.EqualTo(paths.App));
        Assert.That(WindowsIntegration.RegisteredRoot(places), Is.EqualTo(paths.Root));
    }

    /// <summary>
    /// Review RVT6 (A2), the other side: a file put where that copy was is not the copy this process made. With the
    /// installer gone, the copy that could not be made is said as before.
    /// </summary>
    [Test]
    public void A_file_put_where_the_copy_was_is_not_taken_for_the_copy_made()
    {
        string downloaded = Path.Combine(directory, "downloaded", WindowsIntegration.InstallerName);
        Directory.CreateDirectory(Path.GetDirectoryName(downloaded)!);
        File.Copy(Original, downloaded);
        WindowsPlaces mine = places with { Installer = OwnInstaller.At(downloaded) };
        Directory.CreateDirectory(Path.GetDirectoryName(places.Link)!);
        string uninstaller = Path.Combine(paths.Root, WindowsIntegration.InstallerName);
        WindowsIntegration.Register(paths, "9.9.9", 1000, mine);

        File.Delete(uninstaller);
        File.WriteAllText(uninstaller, "something else");
        File.Delete(downloaded);
        NotRegisteredException refused = Assert.Throws<NotRegisteredException>(
            () => WindowsIntegration.Register(paths, "9.9.9", 1000, mine))!;

        Assert.That(refused.Missing, Is.EqualTo(RegistrationParts.Uninstaller));
        Assert.That(refused.InstallerGone, Is.True);
    }

    /// <summary>
    /// Review RVT4 (I3): a registration that gives no installer of its own copies the one told as the process started
    /// (here the test host, told by the start Main itself runs: <see cref="StartsAsMainDoes"/>), never one read now.
    /// </summary>
    [Test]
    public void The_installer_copied_is_the_one_told_as_the_process_started()
    {
        Assert.That(places.Installer, Is.SameAs(OwnInstaller.Running));
        Assert.That(OwnInstaller.Running.StartedFrom, Is.EqualTo(Environment.ProcessPath));
    }

    /// <summary>
    /// INS3 (blind review): with no entry to keep it in, another installation's «BAXY» shortcut is not replaced (the
    /// uninstall could never put it back), and is named as missing; «try again» keeps it and then takes its name.
    /// </summary>
    [Test]
    public void Another_installations_shortcut_waits_for_the_entry_that_keeps_it()
    {
        string otherApp = Path.Combine(directory, "Other", "app", "BAXY.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(otherApp)!);
        File.WriteAllText(otherApp, "the other app");
        Directory.CreateDirectory(Path.GetDirectoryName(places.Link)!);
        ShellLink.Write(places.Link, otherApp, "BAXY");
        byte[] others = File.ReadAllBytes(places.Link);
        OwnInstaller own = OwnInstaller.At(Running(out _));
        WindowsPlaces running = places with { Installer = own };
        string uninstaller = Path.Combine(paths.Root, WindowsIntegration.InstallerName);
        Directory.CreateDirectory(uninstaller);

        NotRegisteredException refused = Assert.Throws<NotRegisteredException>(
            () => WindowsIntegration.Register(paths, "9.9.9", 1000, running))!;

        Assert.That(refused.Missing, Is.EqualTo(RegistrationParts.Entry | RegistrationParts.Shortcut));
        Assert.That(File.ReadAllBytes(places.Link), Is.EqualTo(others), "the other's shortcut, untouched");

        Directory.Delete(uninstaller);
        WindowsIntegration.Register(paths, "9.9.9", 1000, running);

        Assert.That(ShellLink.Target(places.Link), Is.EqualTo(paths.App));
        using RegistryKey? entry = Registry.CurrentUser.OpenSubKey(places.UninstallKey);
        Assert.That(entry?.GetValue("ReplacedStartLink"), Is.EqualTo(others), "kept for the uninstall to put it back");
    }

    /// <summary>INS3: the installed copy run again is already the copy that uninstalls; it is not copied onto itself.</summary>
    [Test]
    public void The_installed_uninstaller_run_again_registers_with_itself()
    {
        OwnInstaller own = OwnInstaller.At(Running(out _, into: paths.Root));
        WindowsPlaces running = places with { Installer = own };
        Directory.CreateDirectory(Path.GetDirectoryName(places.Link)!);

        WindowsIntegration.Register(paths, "9.9.9", 1000, running);

        Assert.That(WindowsIntegration.RegisteredRoot(places), Is.EqualTo(paths.Root));
        Assert.That(File.ReadAllBytes(Path.Combine(paths.Root, WindowsIntegration.InstallerName)), Is.EqualTo(File.ReadAllBytes(Original)));
    }

    [Test]
    public void Licenses_refused_leave_the_entry_and_the_shortcut_and_are_named()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(places.Link)!);
        // A file has the name of the licenses folder.
        File.WriteAllText(Path.Combine(paths.Root, "licenses"), "not a folder");

        NotRegisteredException refused = Assert.Throws<NotRegisteredException>(
            () => WindowsIntegration.Register(paths, "9.9.9", 1000, places))!;

        Assert.That(refused.Missing, Is.EqualTo(RegistrationParts.Licenses));
        Assert.That(WindowsIntegration.RegisteredRoot(places), Is.EqualTo(paths.Root));
        Assert.That(File.Exists(places.Link), Is.True);
    }

    [Test]
    public void A_shortcut_refused_is_named_alone()
    {
        File.WriteAllText(Path.GetDirectoryName(places.Link)!, "not a folder");

        NotRegisteredException refused = Assert.Throws<NotRegisteredException>(
            () => WindowsIntegration.Register(paths, "9.9.9", 1000, places))!;

        Assert.That(refused.Missing, Is.EqualTo(RegistrationParts.Shortcut));
    }

    [Test]
    public void The_screen_names_only_what_is_missing()
    {
        foreach (string language in (string[])["es", "en"])
        {
            Texts texts = Texts.For(language);

            string body = texts.NotRegisteredBodyFor(RegistrationParts.Shortcut | RegistrationParts.Licenses);

            Assert.That(body, Does.Contain(texts.MissingShortcut).And.Contain(texts.MissingLicenses));
            Assert.That(body, Does.Not.Contain(texts.MissingEntry).And.Not.Contain(texts.MissingUninstaller));
        }
    }

    /// <summary>
    /// The browser clears its folder: it is moved away, as Windows lets it be with the exe running. The antivirus may still
    /// be reading the exe just copied, and a folder with a file open in it refuses the move: it is tried for a while.
    /// </summary>
    private void Cleared(string folder)
    {
        for (Stopwatch waited = Stopwatch.StartNew(); ; Thread.Sleep(100))
        {
            try
            {
                Directory.Move(folder, Path.Combine(directory, "cleared"));
                return;
            }
            catch (IOException) when (waited.Elapsed < TimeSpan.FromSeconds(15))
            {
            }
        }
    }

    private static string Original => Path.Combine(Environment.SystemDirectory, "PING.EXE");

    /// <summary>
    /// An installer as a browser leaves it, running from a temporary folder of its own: a copy of Windows' ping.exe under
    /// the installer's name, which waits a minute with no window. The test closes it by its PID. Its path is returned.
    /// </summary>
    private string Running(out string folder, string? into = null)
    {
        folder = into ?? Path.Combine(directory, "scoped_dir" + Path.GetRandomFileName());
        Directory.CreateDirectory(folder);
        string exe = Path.Combine(folder, WindowsIntegration.InstallerName);
        File.Copy(Original, exe);
        ProcessStartInfo start = new(exe) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in (string[])["-n", "60", "127.0.0.1"])
        {
            start.ArgumentList.Add(argument);
        }

        Process process = Process.Start(start) ?? throw new InvalidOperationException("ping did not start");
        started.Add(process);
        // Its modules are listed once the loader has mapped them.
        for (Stopwatch waited = Stopwatch.StartNew(); ; Thread.Sleep(50))
        {
            try
            {
                _ = process.MainModule;
                return exe;
            }
            catch (Win32Exception) when (waited.Elapsed < TimeSpan.FromSeconds(5))
            {
            }
        }
    }
}

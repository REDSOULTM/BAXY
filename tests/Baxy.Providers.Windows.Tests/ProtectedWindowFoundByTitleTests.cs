using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Baxy.Contracts;
using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// WIN3 (RVQ16 A6): a window of a protected process that a look found by its whole title only is seen and never acted on:
/// <see cref="VisibleControlSurface.ActRefused"/> judges the window by its process, whatever its title says or became,
/// and a click, a text and a key aimed at it come back protected_window with nothing sent. The window is a real one, made
/// by a PowerShell process of this test (never shown: its handle is created, nothing more) and closed by its PID.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class ProtectedWindowFoundByTitleTests
{
    private const string Title = "WIN3-PROTEGIDA";

    private Process? _owner;
    private nint _window;

    [OneTimeSetUp]
    public void MakeTheProtectedWindow()
    {
        // Only the handle of a form is created (Form.Handle), so no window is shown and none takes the focus.
        const string script =
            "Add-Type -AssemblyName System.Windows.Forms; $f = New-Object System.Windows.Forms.Form; $f.Text = '" + Title + "'; "
            + "[Console]::Out.WriteLine($f.Handle.ToInt64()); [Console]::Out.Flush(); "
            + "$until = (Get-Date).AddSeconds(120); while ((Get-Date) -lt $until) { [System.Windows.Forms.Application]::DoEvents(); Start-Sleep -Milliseconds 100 }";
        var start = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add(script);
        _owner = Process.Start(start);
        Assume.That(_owner, Is.Not.Null, "this machine starts no PowerShell for the fixture");
        Task<string?> line = _owner!.StandardOutput.ReadLineAsync();
        Assume.That(line.Wait(TimeSpan.FromSeconds(60)) && long.TryParse(line.Result, out long handle) && handle > 0, Is.True,
            "the fixture's window was not made");
        _window = checked((nint)long.Parse(line.Result!, System.Globalization.CultureInfo.InvariantCulture));
        Assume.That(IsWindow(_window), Is.True);
    }

    [OneTimeTearDown]
    public void CloseIt()
    {
        if (_owner is null)
            return;
        try
        {
            if (!_owner.HasExited)
                _owner.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already gone.
        }

        _owner.Dispose();
    }

    [Test]
    public void TheWindowOfAProtectedProcessFoundByItsTitleIsRefusedForEveryAct()
    {
        Assert.That(VisibleControlSurface.ActRefused(_window), Is.True);
    }

    [TestCase("input.visible.click", """{"label":"Aceptar","window":{W}}""")]
    [TestCase("input.text.type", """{"text":"hola","window":{W}}""")]
    [TestCase("input.key.press", """{"key":"Enter","window":{W}}""")]
    public void AClickATextAndAKeyAtThatWindowAreProtectedWindowWithNothingSent(string operation, string arguments)
    {
        using var provider = new WindowsExternalCapabilityProvider(
            [], actRefused: WindowsExternalCapabilityProvider.ActOnProtectedWindow);
        using JsonDocument given = JsonDocument.Parse(arguments.Replace("{W}", ((long)_window).ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));

        ExternalCapabilityReceipt receipt = provider.InvokeAsync(operation, given.RootElement.Clone(), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();

        Assert.Multiple(() =>
        {
            Assert.That(receipt.ErrorCode, Is.EqualTo("protected_window"));
            Assert.That(receipt.EffectMayHaveOccurred, Is.False);
        });
    }

    // The look keeps the handle of the window, not its title: a title that changes between the look and the act changes
    // nothing for the act (it is judged by the window's process), and the new title no longer names it by a part.
    [Test]
    public void ATitleThatChangesBetweenTheLookAndTheActLeavesTheActRefused()
    {
        string before = ReadTitle(_window);
        try
        {
            Assert.That(WindowsVisibleControlAdapter.OnlyWindowTitled(Title, [new("powershell", before, _window)])?.Handle, Is.EqualTo(_window));

            Assert.That(SetWindowText(_window, "otro nombre cualquiera"), Is.True);

            Assert.Multiple(() =>
            {
                Assert.That(VisibleControlSurface.ActRefused(_window), Is.True);
                Assert.That(WindowsVisibleControlAdapter.OnlyWindowTitled(Title, [new("powershell", ReadTitle(_window), _window)]), Is.Null);
            });
        }
        finally
        {
            _ = SetWindowText(_window, before);
        }
    }

    private static string ReadTitle(nint window)
    {
        var text = new char[256];
        int length = GetWindowText(window, text, text.Length);
        return new string(text, 0, Math.Max(0, length));
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindow(nint window);

    [DllImport("user32.dll", EntryPoint = "SetWindowTextW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool SetWindowText(nint window, string text);

    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowText(nint window, [Out] char[] text, int count);
}

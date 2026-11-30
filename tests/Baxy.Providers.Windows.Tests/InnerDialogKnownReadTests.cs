using System.Diagnostics;
using System.Text;
using System.Text.Json;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// SEG12 (RVS6 A-2): la relectura de una ventana guardada va derecha al cuadro que conoce (SEG8, known). Que ese cuadro
/// ya no exista (UI Automation lo dice: ElementNotAvailableException) es «ido»; cualquier otro fallo de esa lectura (COM
/// ocupado, tiempo agotado con el hilo de la aplicación ocupado) no dice nada del cuadro: no leído, y la ventana sigue
/// guardada. Antes contaba como ido, y con el recorrido cortado la ventana se soltaba con el cuadro delante. La función
/// del worker, sacada del guion, con dobles de lo que lee: nada llega al escritorio.
/// </summary>
[TestFixture]
public sealed class InnerDialogKnownReadTests
{
    [TestCase("System.Windows.Automation.ElementNotAvailableException", true)]
    [TestCase("System.Runtime.InteropServices.COMException", false)]
    [TestCase("System.TimeoutException", false)]
    // SEG14 (RVS7 A-4): thrown by a UI Automation method itself (an element for a window that no longer exists), as
    // PowerShell hands it on: wrapped in a MethodInvocationException, which the typed catch unwraps.
    [TestCase("uia", true)]
    public void OnlyAKnownDialogThatNoLongerExistsIsGone(string thrown, bool gone)
    {
        JsonElement answer = RunWorker(thrown);

        Assert.Multiple(() =>
        {
            Assert.That(answer.GetProperty("ok").GetBoolean(), Is.EqualTo(gone), answer.GetRawText());
            if (gone)
                Assert.That(answer.GetProperty("gone").GetBoolean(), Is.True);
            else
                Assert.That(answer.GetProperty("error").GetString(), Is.EqualTo("inner_not_read"));
        });
    }

    // SEG16 (RVS8 A-3): the worker keeps the dialogs it found by their id (SEG8) and no longer drops one gone (SEG14), so
    // its table filled sooner, and full (32) it was emptied at once: the id of the dialog a big window is kept for went
    // with it, the reread of that window no longer saw it gone, and the window stayed kept for as long as it lived (Enter
    // and text refused for a dialog that no longer waited). Full, the one seen longest ago goes, never the one asked for.
    // Its id is found among 31 older ones, and one more is seen elsewhere (or, cut short, while it is asked for gone):
    // asked for again, it is still known, and gone.
    [TestCase("elsewhere")]
    [TestCase("asked")]
    public void TheKeptDialogsIdOutlivesAFullTableOfDialogsSeen(string last)
    {
        JsonElement answer = Run("""
            function Get-Root($hwnd){ return @{ root='window' } }
            function Get-InnerWindows($root,[int]$depth,$clock=$null,[int]$budget=0){ $script:InnerPartial=$script:Cut; return ,@($script:Walk) }
            function Test-InnerUnder($w,[long]$hwnd){ return $false }
            function Read-InnerDialog($w){ return @{ id=[string]$w; title='T'; buttons=@('Aceptar') } }
            $script:InnerDialogDepth=4
            $script:Cut=$false
            if($env:BAXY_INNER_LAST -eq 'asked'){ $script:Walk=@('known.1'); $null=Do-InnerDialogs ([pscustomobject]@{ hwnd=1 }) }
            for($n=0; $n -lt 31; $n++){ $script:Walk=@("old.$n"); $null=Do-InnerDialogs ([pscustomobject]@{ hwnd=2 }) }
            if($env:BAXY_INNER_LAST -eq 'asked'){
              $script:Cut=$true; $script:Walk=@('next.1'); $null=Do-InnerDialogs ([pscustomobject]@{ hwnd=1; budgetMs=300; known='known.1' })
            } else {
              $script:Walk=@('known.1'); $null=Do-InnerDialogs ([pscustomobject]@{ hwnd=1 })
              $script:Walk=@('other.1'); $null=Do-InnerDialogs ([pscustomobject]@{ hwnd=2 })
            }
            $script:Cut=$true; $script:Walk=@()
            Do-InnerDialogs ([pscustomobject]@{ hwnd=1; budgetMs=300; known='known.1' }) | ConvertTo-Json -Compress
            """, last: last);

        Assert.Multiple(() =>
        {
            Assert.That(answer.GetProperty("ok").GetBoolean(), Is.True, answer.GetRawText());
            Assert.That(answer.TryGetProperty("gone", out JsonElement gone) && gone.GetBoolean(), Is.True,
                "still known: its reread says it went");
        });
    }

    private static JsonElement RunWorker(string thrown) => Run("""
            # The window is there; the walk is cut short with none found; the known dialog's read throws.
            function Get-Root($hwnd){ return @{ root='window' } }
            function Get-InnerWindows($root,[int]$depth,$clock=$null,[int]$budget=0){ $script:InnerPartial=$true; return ,@() }
            function Test-InnerUnder($w,[long]$hwnd){
              if($env:BAXY_INNER_THROWN -eq 'uia'){ $null=[System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]0x7FFFFF0); return $true }
              throw (New-Object $env:BAXY_INNER_THROWN 'read failed')
            }
            function Read-InnerDialog($w){ return $null }
            $script:InnerDialogDepth=4
            $script:InnerSeen=@{ 'known.1'='dialog' }
            Do-InnerDialogs ([pscustomobject]@{ hwnd=1; budgetMs=300; known='known.1' }) | ConvertTo-Json -Compress
            """, thrown: thrown);

    // The worker's own Do-InnerDialogs (and what keeps its table, with the table as the worker starts it), taken out of
    // the script; the case gives the doubles of what it reads and the commands.
    private static JsonElement Run(string cases, string thrown = "", string last = "")
    {
        string script = """
            $ErrorActionPreference='Stop'
            [Console]::OutputEncoding=New-Object System.Text.UTF8Encoding($false)
            Add-Type -AssemblyName UIAutomationClient
            Add-Type -AssemblyName UIAutomationTypes
            $tokens=$null;$errors=$null
            $ast=[System.Management.Automation.Language.Parser]::ParseFile($env:BAXY_INNER_WORKER,[ref]$tokens,[ref]$errors)
            if($errors.Count -gt 0){ throw 'worker does not parse' }
            $found=@($ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Do-InnerDialogs' },$true))
            if($found.Count -ne 1){ throw 'worker function missing' }
            . ([scriptblock]::Create($found[0].Extent.Text))
            foreach($kept in @($ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Set-InnerSeen' },$true))){ . ([scriptblock]::Create($kept.Extent.Text)) }
            foreach($table in @($ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.AssignmentStatementAst] -and $node.Left.Extent.Text -match '^\$script:InnerSeen(Limit)?$' },$false))){ . ([scriptblock]::Create($table.Extent.Text)) }

            """ + cases;
        var start = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand" })
            start.ArgumentList.Add(argument);
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        string worker = Path.Combine(AppContext.BaseDirectory, "DesktopUiaWorker.ps1");
        Assume.That(File.Exists(worker), "the worker script is copied next to the tests");
        start.Environment["BAXY_INNER_WORKER"] = worker;
        start.Environment["BAXY_INNER_THROWN"] = thrown;
        start.Environment["BAXY_INNER_LAST"] = last;
        using Process process = Process.Start(start)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = ChildOutput.Read(process);
        Assert.That(process.WaitForExit(60_000), Is.True, "the worker function answers");
        Assert.That(process.ExitCode, Is.EqualTo(0), error.Result);
        return JsonDocument.Parse(output).RootElement.Clone();
    }
}

using System.Text.Json;
using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// RCB1, caso 6: an emptying of the bin is judged by the count after it, not by the cmdlet's error.
/// </summary>
[TestFixture]
public sealed class RecycleBinCountAfterTests
{
    // RCB1, caso 6 (S2·13, grupo 23): «vaciar la papelera» came back recycle_bin_empty_process_failed twice while the bin was
    // left with 0 items. Clear-RecycleBin reports an error for a drive whose bin it cannot reach after emptying the others,
    // and the script stopped there (-ErrorAction Stop), before its own count. The real script runs in Windows PowerShell
    // with the cmdlet and the bin doubled (nothing of this PC's bin is touched): the count after it decides.
    [TestCase(true)]
    [TestCase(false)]
    public async Task AnEmptyingWhoseCmdletReportsAnErrorIsJudgedByTheCountAfter(bool emptied)
    {
        string doubles = """
            $global:BaxyFakeBin=[System.Collections.ArrayList]@('uno','dos')
            $global:BaxyFakeEmpties=$EMPTIES$
            function global:Clear-RecycleBin { [CmdletBinding()] param([switch]$Force) if($global:BaxyFakeEmpties){ $global:BaxyFakeBin.Clear() }; Write-Error 'The system cannot find the path specified.' }
            function global:New-Object { param([string]$ComObject) $folder=[pscustomobject]@{}; $folder | Add-Member ScriptMethod Items { ,@($global:BaxyFakeBin.ToArray()) }; $shell=[pscustomobject]@{ Folder=$folder }; $shell | Add-Member ScriptMethod Namespace { param($place) $this.Folder }; $shell }

            """.Replace("$EMPTIES$", emptied ? "$true" : "$false", StringComparison.Ordinal);
        var adapter = new WindowsRecycleBinAdapter(new DoubledPowerShell(doubles), () => emptied ? 0 : 2);

        ExternalCapabilityReceipt receipt = await adapter.InvokeAsync(
            "system.recyclebin.empty", JsonDocument.Parse("{}").RootElement.Clone(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(receipt.Verified, Is.EqualTo(emptied));
            Assert.That(receipt.ErrorCode, Is.EqualTo(emptied ? null : "recycle_bin_empty_postread_failed"));
            Assert.That(receipt.EffectObserved, Is.EqualTo(emptied));
            if (emptied)
                Assert.That(receipt.Result?.GetProperty("afterCount").GetInt32(), Is.Zero);
        });
    }

    // Runs the adapter's script in Windows PowerShell with the doubles defined before it.
    private sealed class DoubledPowerShell(string doubles) : IExternalProcessRunner
    {
        public ValueTask<ExternalProcessResult> RunAsync(
            string executable, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            string[] doubled = arguments.ToArray();
            int command = Array.IndexOf(doubled, "-Command") + 1;
            doubled[command] = doubles + doubled[command];
            return new ExternalProcessRunner().RunAsync(executable, doubled, timeout, cancellationToken);
        }
    }
}

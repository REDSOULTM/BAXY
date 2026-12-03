using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Baxy.Providers.Windows.Infrastructure;
using Microsoft.Win32;

namespace Baxy.Providers.Windows.External;

internal sealed class MicrosoftAccountAdapter : IExternalOperationAdapter
{
    private const string CalendarScript = """
        $ErrorActionPreference='Stop'
        $input=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($args[0]))|ConvertFrom-Json
        $effect=$false
        try {
          if($input.attachOnly){$outlook=[Runtime.InteropServices.Marshal]::GetActiveObject('Outlook.Application')}else{$outlook=New-Object -ComObject Outlook.Application}
          $session=$outlook.GetNamespace('MAPI')
          $calendar=$session.GetDefaultFolder(9)
          $start=[DateTimeOffset]::Parse($input.startUtc).UtcDateTime
          $end=[DateTimeOffset]::Parse($input.endUtc).UtcDateTime
          if($input.action -eq 'list') {
            # Auditoría final (regla 3): an appointment whose fields could not be read is counted, never dropped, and a
            # list cut at 200 says so. Ronda final 40: sorted by [Start] before IncludeRecurrences and then restricted, the
            # order Outlook's Items.IncludeRecurrences documentation requires for recurring appointments to be expanded.
            $events=@();$unread=0;$truncated=$false;$items=$calendar.Items;$items.Sort('[Start]');$items.IncludeRecurrences=$true
            $filter="[Start] < '"+$end.ToLocalTime().ToString('g')+"' AND [End] > '"+$start.ToLocalTime().ToString('g')+"'"
            $restricted=$items.Restrict($filter)
            foreach($item in $restricted) {
              if($events.Count -ge 200){$truncated=$true;break}
              try {
                $itemStart=([DateTime]$item.Start).ToUniversalTime()
                $itemEnd=([DateTime]$item.End).ToUniversalTime()
                if($itemEnd -gt $start -and $itemStart -lt $end) {
                  $events+=@([pscustomobject]@{entryId=[string]$item.EntryID;title=[string]$item.Subject;startUtc=$itemStart.ToString('O');endUtc=$itemEnd.ToString('O')})
                }
              } catch {$unread++}
            }
            [pscustomobject]@{ok=$true;effectObserved=$false;events=$events;unreadCount=$unread;truncated=$truncated}|ConvertTo-Json -Depth 5 -Compress
          } else {
            $appointment=$outlook.CreateItem(1)
            $appointment.Subject=[string]$input.title
            $appointment.Start=$start.ToLocalTime()
            $appointment.End=$end.ToLocalTime()
            $appointment.Save();$effect=$true
            $entry=[string]$appointment.EntryID
            $verified=$session.GetItemFromID($entry)
            $ok=([string]$verified.Subject -ceq [string]$input.title) -and (([DateTime]$verified.Start).ToUniversalTime() -eq $start) -and (([DateTime]$verified.End).ToUniversalTime() -eq $end)
            if(-not $ok){[pscustomobject]@{ok=$false;effectObserved=$true;error='outlook_calendar_postread_mismatch';entryId=$entry;title=[string]$verified.Subject;startUtc=([DateTime]$verified.Start).ToUniversalTime().ToString('O');endUtc=([DateTime]$verified.End).ToUniversalTime().ToString('O')}|ConvertTo-Json -Compress;exit 2}
            [pscustomobject]@{ok=$true;effectObserved=$true;entryId=$entry;title=[string]$verified.Subject;startUtc=([DateTime]$verified.Start).ToUniversalTime().ToString('O');endUtc=([DateTime]$verified.End).ToUniversalTime().ToString('O')}|ConvertTo-Json -Depth 4 -Compress
          }
        } catch {
          [pscustomobject]@{ok=$false;effectObserved=$effect;error='outlook_calendar_com_failed'}|ConvertTo-Json -Compress
          exit 2
        }
        """;

    private const string MailScript = """
        $ErrorActionPreference='Stop'
        $input=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($args[0]))|ConvertFrom-Json
        $effect=$false
        try {
          $outlook=New-Object -ComObject Outlook.Application
          $session=$outlook.GetNamespace('MAPI')
          $inbox=$session.GetDefaultFolder(6)
          # Encargo 65: whose Inbox this is (its store's name, the account's address in a usual profile).
          $account='';try{$account=[string]$inbox.Store.DisplayName}catch{}
          $items=$inbox.Items;$items.Sort('[ReceivedTime]',$true)
          $latest=$null;$candidate=$items.GetFirst()
          for($index=0;$index -lt 100 -and $null -ne $candidate;$index++){
            if([int]$candidate.Class -eq 43){$latest=$candidate;break}
            $candidate=$items.GetNext()
          }
          # Auditoría final (regla 3): what was looked at is what is said: the whole inbox without a mail item (it may
          # hold invitations or receipts), or only its newest 100 items.
          if($null -eq $latest){if($null -eq $candidate){throw 'outlook_inbox_has_no_mail_item'};throw 'outlook_no_mail_in_latest_100_items'}
          $entryId=[string]$latest.EntryID
          $verified=$session.GetItemFromID($entryId)
          if($null -eq $verified -or [string]$verified.EntryID -cne $entryId){throw 'outlook_latest_identity_mismatch'}
          $sender=[string]$verified.SenderEmailAddress
          try {$exchange=$verified.Sender.GetExchangeUser();if($null -ne $exchange -and $exchange.PrimarySmtpAddress){$sender=[string]$exchange.PrimarySmtpAddress}}catch{}
          $body=[string]$verified.Body;$bodyLength=$body.Length;if($body.Length -gt 6000){$body=$body.Substring(0,6000)}
          $subject=[string]$verified.Subject
          $received=([DateTime]$verified.ReceivedTime).ToUniversalTime()
          # Renew al máximo (w8): the reply goes only to the mail the person's yes named (expectedMessageId, the opaque id
          # email.latest.read gave, computed as the adapter's Opaque); a newer mail is said and nothing is sent.
          $sha=[Security.Cryptography.SHA256]::Create()
          $messageId='email_'+(-join ($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($entryId))|ForEach-Object {$_.ToString('x2')})).Substring(0,24)
          $expected=[string]$input.expectedMessageId
          if($input.action -eq 'reply' -and $expected.Length -gt 0 -and $messageId -cne $expected) {
            [pscustomobject]@{ok=$false;effectObserved=$false;error='email_latest_changed';entryId=$entryId;subject=$subject;sender=$sender;receivedUtc=$received.ToString('O')}|ConvertTo-Json -Compress
            exit 2
          }
          if($input.action -eq 'read') {
            [pscustomobject]@{ok=$true;effectObserved=$false;entryId=$entryId;subject=$subject;sender=$sender;receivedUtc=$received.ToString('O');body=$body;bodyLength=$bodyLength;account=$account}|ConvertTo-Json -Depth 4 -Compress
            exit 0
          }
          $text=[string]$input.text
          $baseline=[DateTime]::UtcNow
          $reply=$verified.Reply()
          $reply.Body=$text+"`r`n`r`n"+[string]$reply.Body
          # Ronda final 33 (regla 3): only a sent mail of the same conversation is this reply (another «ok» sent a minute
          # ago would pass on its text alone).
          $conversation=[string]$verified.ConversationID
          $reply.Send();$effect=$true
          $sentFolder=$session.GetDefaultFolder(5)
          $sent=$null
          for($attempt=0;$attempt -lt 30 -and $null -eq $sent;$attempt++){
            Start-Sleep -Milliseconds 500
            $sentItems=$sentFolder.Items;$sentItems.Sort('[SentOn]',$true);$seen=0
            foreach($candidate in $sentItems){
              if($seen++ -ge 50){break}
              try {
                $sentOn=([DateTime]$candidate.SentOn).ToUniversalTime()
                if($sentOn -ge $baseline.AddMinutes(-1) -and $conversation.Length -gt 0 -and [string]$candidate.ConversationID -eq $conversation -and ([string]$candidate.Body).StartsWith($text,[StringComparison]::Ordinal)){$sent=$candidate;break}
              }catch{}
            }
          }
          if($null -eq $sent){throw 'outlook_sent_postread_missing'}
          [pscustomobject]@{ok=$true;effectObserved=$true;entryId=$entryId;subject=$subject;sender=$sender;receivedUtc=$received.ToString('O');body=$body;bodyLength=$bodyLength;sentEntryId=[string]$sent.EntryID;sentUtc=([DateTime]$sent.SentOn).ToUniversalTime().ToString('O')}|ConvertTo-Json -Depth 4 -Compress
        } catch {
          $code=[string]$_.Exception.Message;if(@('outlook_inbox_has_no_mail_item','outlook_no_mail_in_latest_100_items','outlook_latest_identity_mismatch','outlook_sent_postread_missing') -notcontains $code){$code='outlook_mail_com_failed'}
          [pscustomobject]@{ok=$false;effectObserved=$effect;error=$code}|ConvertTo-Json -Compress
          exit 2
        }
        """;

    private readonly string _documentsRoot;
    private readonly IExternalProcessRunner _runner;
    private readonly bool _requireOutlookProfileProbe;
    private readonly Func<string, string?> _associatedCommand;
    private readonly Func<bool> _outlookOpen;

    internal MicrosoftAccountAdapter()
        : this(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify), "BAXY"),
            new ExternalProcessRunner(),
            requireOutlookProfileProbe: true)
    {
    }

    // associatedCommand: the open command Windows has for a file extension (AssocQueryString), null with none.
    // outlookOpen: whether Outlook is running now (StartsNothing), its process by default.
    internal MicrosoftAccountAdapter(
        string documentsRoot,
        IExternalProcessRunner runner,
        bool requireOutlookProfileProbe = false,
        Func<string, string?>? associatedCommand = null,
        Func<bool>? outlookOpen = null)
    {
        _documentsRoot = Path.GetFullPath(documentsRoot);
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _requireOutlookProfileProbe = requireOutlookProfileProbe;
        _associatedCommand = associatedCommand ?? Applications.InvokerLaunch.AssociatedCommand;
        _outlookOpen = outlookOpen ?? OutlookIsRunning;
    }

    public bool CanHandle(string operation) => operation is
        "calendar.event.create" or "calendar.event.list"
        or "email.latest.read" or "email.latest.reply" or "email.send"
        or "office.document.create" or "office.document.read";

    public async ValueTask<ExternalCapabilityReceipt> InvokeAsync(
        string operation,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var effectBoundary = new ExternalEffectBoundary();
        try
        {
            return operation switch
            {
                "calendar.event.create" => await CalendarAsync(
                    operation, arguments, true, effectBoundary, cancellationToken)
                    .ConfigureAwait(false),
                "calendar.event.list" => await CalendarAsync(
                    operation, arguments, false, effectBoundary, cancellationToken)
                    .ConfigureAwait(false),
                "email.latest.read" => await MailAsync(
                    operation, arguments, false, effectBoundary, cancellationToken)
                    .ConfigureAwait(false),
                "email.latest.reply" => await MailAsync(
                    operation, arguments, true, effectBoundary, cancellationToken)
                    .ConfigureAwait(false),
                "email.send" => await SendMailAsync(
                    operation, arguments, effectBoundary, cancellationToken)
                    .ConfigureAwait(false),
                "office.document.create" => await CreateDocumentAsync(
                    operation, arguments, effectBoundary, cancellationToken)
                    .ConfigureAwait(false),
                "office.document.read" => await ReadDocumentAsync(operation, arguments, cancellationToken)
                    .ConfigureAwait(false),
                _ => ExternalJson.Failure(operation, "external_operation_not_supported"),
            };
        }
        catch (OperationCanceledException) when (
            cancellationToken.IsCancellationRequested && effectBoundary.WasCrossed)
        {
            return effectBoundary.Failure(operation, "microsoft_desktop_adapter_failed");
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException or InvalidDataException or JsonException
            or TimeoutException)
        {
            return effectBoundary.Failure(operation, "microsoft_desktop_adapter_failed");
        }
    }

    private async ValueTask<ExternalCapabilityReceipt> MailAsync(
        string operation,
        JsonElement arguments,
        bool reply,
        ExternalEffectBoundary effectBoundary,
        CancellationToken cancellationToken)
    {
        if (_requireOutlookProfileProbe && !HasClassicOutlookProfile())
            return ExternalJson.Failure(operation, "outlook_profile_not_configured");
        string? text = reply ? ExternalJson.RequiredString(arguments, "text") : null;
        string? expected = null;
        if (reply && !TryExpectedMessageId(arguments, out expected))
            return ExpectedMessageIdInvalid(operation);
        string input = ExternalJson.Create(writer =>
        {
            writer.WriteStartObject(); writer.WriteString("action", reply ? "reply" : "read");
            if (text is not null) writer.WriteString("text", text);
            if (expected is not null) writer.WriteString("expectedMessageId", expected);
            writer.WriteEndObject();
        }).GetRawText();
        if (reply)
        {
            effectBoundary.Cross(cancellationToken);
        }
        ExternalProcessResult process = await RunPowerShellAsync(MailScript, input, cancellationToken)
            .ConfigureAwait(false);
        using JsonDocument response = ParseProcessJson(process);
        bool effect = response.RootElement.TryGetProperty("effectObserved", out JsonElement observed)
            && observed.ValueKind == JsonValueKind.True;
        // Renew al máximo (w8): the script refused before Reply() because the newest mail is not the one named; nothing
        // was sent, and the result names the mail that is newest now.
        if (reply && !effect && ErrorCode(response.RootElement, string.Empty) == LatestChanged)
            return LatestMailRefusal(operation, response.RootElement, expected);
        if (!IsOk(response.RootElement))
            return effectBoundary.Failure(operation, ErrorCode(response.RootElement, "outlook_mail_operation_failed"), effect);
        JsonElement result = EmailResult(response.RootElement, reply, text);
        return ExternalJson.Success(operation, result, effect);
    }

    // What email.latest.read looked at, and what it did not.
    internal const string ReadCovers = "only the newest mail of the default Inbox of the account set up in Outlook on "
        + "this PC; it searched no sender, subject nor other mail account";

    private const string LatestChanged = "email_latest_changed";
    private const string MessageIdRequired = "email_reply_message_id_required";

    private static readonly System.Text.RegularExpressions.Regex DotRuns = new(
        @"\.{2,}", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex MessageIdShape = new(
        "^email_[0-9a-f]{24}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // Renew al máximo (w8): before the person is asked to send a reply, the reply is bound to one mail. Without
    // expectedMessageId the «sí» named only {text}, and a mail that arrived between the yes and the run got the reply
    // (another person). A reply that names no mail, or names one that is no longer the newest, fails here with the mail
    // that is newest now (its messageId, sender, subject and time), so the yes asked next names it; the run compares
    // again in the script, before Reply(). Read only: the read is email.latest.read's own.
    public async ValueTask<ExternalCapabilityReceipt?> PreflightAsync(
        string operation,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        if (operation != "email.latest.reply")
            return null;
        if (!TryExpectedMessageId(arguments, out string? expected))
            return ExpectedMessageIdInvalid(operation);
        ExternalCapabilityReceipt read;
        try
        {
            read = await MailAsync("email.latest.read", default, false, new ExternalEffectBoundary(), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidDataException or JsonException or TimeoutException or KeyNotFoundException
            or InvalidOperationException)
        {
            read = ExternalJson.FailureBeforeEffect("email.latest.read", "outlook_mail_operation_failed");
        }

        if (!read.Verified || read.Result is not { } latest)
        {
            // The newest mail could not be read: with a mail named, the run reads and compares again; with none, no yes
            // is asked for a reply bound to no mail, and the read's own failure says why.
            return expected is not null
                ? null
                : new ExternalCapabilityReceipt(operation, false, false, MessageIdNext(null, null),
                    read.ErrorCode ?? MessageIdRequired);
        }

        string? now = latest.GetProperty("messageId").GetString();
        if (expected is not null && string.Equals(now, expected, StringComparison.Ordinal))
            return null;
        return new ExternalCapabilityReceipt(operation, false, false, MessageIdNext(latest, expected),
            expected is null ? MessageIdRequired : LatestChanged);
    }

    // Absent or null: no mail named (the run replies to the newest, as before; only Bypass runs it without a yes).
    private static bool TryExpectedMessageId(JsonElement arguments, out string? expected)
    {
        expected = null;
        if (arguments.ValueKind != JsonValueKind.Object
            || !arguments.TryGetProperty("expectedMessageId", out JsonElement value)
            || value.ValueKind == JsonValueKind.Null)
            return true;
        if (value.ValueKind != JsonValueKind.String || !MessageIdShape.IsMatch(value.GetString() ?? string.Empty))
            return false;
        expected = value.GetString();
        return true;
    }

    private static ExternalCapabilityReceipt ExpectedMessageIdInvalid(string operation) =>
        new(operation, false, false, ExternalJson.Create(writer =>
        {
            writer.WriteStartObject(); writer.WriteNumber("version", 1);
            writer.WriteString("argument", "expectedMessageId");
            if (ModelAids.On(ModelAids.ReplyMessageIdNext))
            {
                // Encargo 34: the read that gives it comes first, as the call the model makes.
                writer.WriteString("next", $"{Baxy.Kernel.Operations.WireNames.Call("email.latest.read", new())} gives "
                    + "the messageId that expectedMessageId takes (email_ and 24 hex digits); this call sent nothing");
            }
            writer.WriteEndObject();
        }), "email_message_id_invalid");

    private static ExternalCapabilityReceipt LatestMailRefusal(string operation, JsonElement root, string? expected) =>
        new(operation, false, false, MessageIdNext(ExternalJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("messageId", Opaque("email", root.GetProperty("entryId").GetString() ?? string.Empty));
            writer.WriteString("sender", root.GetProperty("sender").GetString());
            writer.WriteString("subject", root.GetProperty("subject").GetString());
            WriteHourHere(writer, "receivedLocal", root.GetProperty("receivedUtc").GetString());
            writer.WriteString("receivedUtc", root.GetProperty("receivedUtc").GetString());
            writer.WriteEndObject();
        }), expected), LatestChanged);

    // The mail that is newest now (null: it could not be read) and, with aid reply_message_id_next, what to do next.
    private static JsonElement MessageIdNext(JsonElement? latest, string? expected) => ExternalJson.Create(writer =>
    {
        writer.WriteStartObject(); writer.WriteNumber("version", 1);
        string? now = null;
        if (latest is { ValueKind: JsonValueKind.Object } mail)
        {
            writer.WriteStartObject("latest");
            foreach (string name in LatestFacts)
            {
                if (mail.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String)
                    writer.WriteString(name, value.GetString());
            }
            writer.WriteEndObject();
            now = mail.TryGetProperty("messageId", out JsonElement id) ? id.GetString() : null;
        }
        if (expected is not null) writer.WriteString("expectedMessageId", expected);
        if (ModelAids.On(ModelAids.ReplyMessageIdNext))
        {
            // Encargo 34: with no newest mail read, the read that gives its messageId comes first, as the call the model
            // makes.
            string why = expected is null ? "a reply names the mail it answers" : "the newest mail is no longer the one named";
            writer.WriteString("next", now is null
                ? $"{Baxy.Kernel.Operations.WireNames.Call("email.latest.read", new())} gives its messageId; this call "
                    + $"sent nothing: {why}"
                : $"nothing was sent: {why}; to answer the mail in latest, call "
                    + $"{Baxy.Kernel.Operations.WireNames.Of("email.latest.reply")} again with expectedMessageId {now}");
        }
        writer.WriteEndObject();
    });

    private static readonly string[] LatestFacts = ["messageId", "sender", "subject", "receivedUtc"];

    // Fase 7 (D4): a mail to a free address from the owner's classic Outlook profile,
    // verified by the copy in Sent Items (recipient, text, time). The address is
    // checked before anything runs; the subject defaults to the text's opening. The
    // copy is the one sent only when one of its recipients' addresses is the address,
    // case aside; the receipt carries the copy's recipients and subject as read.
    // message.send.test (its fixed test destination) sends through the same script.
    internal const string SendMailScript = """
        $ErrorActionPreference='Stop'
        $input=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($args[0]))|ConvertFrom-Json
        $effect=$false
        try {
          $outlook=New-Object -ComObject Outlook.Application
          $session=$outlook.GetNamespace('MAPI')
          $to=[string]$input.to;$text=[string]$input.text;$subject=[string]$input.subject
          $baseline=[DateTime]::UtcNow
          $sentFolder=$session.GetDefaultFolder(5)
          # Goal FT/proveedores (revision de recibos): lo que ya estaba en Enviados no es este envio (el margen de 2 min
          # del reloj dejaba que un correo anterior al mismo destinatario, con el mismo comienzo, lo confirmara).
          $before=@{};$older=$sentFolder.Items;$older.Sort('[SentOn]',$true);$seen=0
          foreach($candidate in $older){ if($seen++ -ge 50){break}; try { $before[[string]$candidate.EntryID]=$true } catch {} }
          $mail=$outlook.CreateItem(0)
          $mail.To=$to;$mail.Subject=$subject;$mail.Body=$text
          $mail.Send();$effect=$true
          $sent=$null
          for($attempt=0;$attempt -lt 40 -and $null -eq $sent;$attempt++){
            Start-Sleep -Milliseconds 500
            $sentItems=$sentFolder.Items;$sentItems.Sort('[SentOn]',$true);$seen=0
            foreach($candidate in $sentItems){
              if($seen++ -ge 50){break}
              try {
                $sentOn=([DateTime]$candidate.SentOn).ToUniversalTime()
                $addresses=@(foreach($recipient in $candidate.Recipients){[string]$recipient.Address})
                if($before.ContainsKey([string]$candidate.EntryID)){continue}
                if($sentOn -ge $baseline.AddMinutes(-2) -and ($addresses | Where-Object {$_ -ieq $to}) -and ([string]$candidate.Body).StartsWith($text,[StringComparison]::Ordinal)){$sent=$candidate;$sentTo=$addresses;break}
              }catch{}
            }
          }
          if($null -eq $sent){throw 'outlook_sent_postread_missing'}
          [pscustomobject]@{ok=$true;effectObserved=$true;sentEntryId=[string]$sent.EntryID;sentUtc=([DateTime]$sent.SentOn).ToUniversalTime().ToString('O');sentTo=@($sentTo);subject=[string]$sent.Subject}|ConvertTo-Json -Compress
        } catch {
          $code=[string]$_.Exception.Message;if($code -cne 'outlook_sent_postread_missing'){$code='outlook_mail_send_failed'}
          [pscustomobject]@{ok=$false;effectObserved=$effect;error=$code}|ConvertTo-Json -Compress
          exit 2
        }
        """;

    private static readonly System.Text.RegularExpressions.Regex MailAddress = new(
        @"^[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,63}$",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    private async ValueTask<ExternalCapabilityReceipt> SendMailAsync(
        string operation,
        JsonElement arguments,
        ExternalEffectBoundary effectBoundary,
        CancellationToken cancellationToken)
    {
        string to = ExternalJson.RequiredString(arguments, "to").Trim();
        string text = ExternalJson.RequiredString(arguments, "text");
        string? subject = arguments.TryGetProperty("subject", out JsonElement subjectElement)
            && subjectElement.ValueKind == JsonValueKind.String
            ? subjectElement.GetString()?.Trim()
            : null;
        if (!MailAddress.IsMatch(to))
            return ExternalJson.Failure(operation, "mail_address_invalid");
        if (_requireOutlookProfileProbe && !HasClassicOutlookProfile())
            return ExternalJson.Failure(operation, "outlook_profile_not_configured");
        // MSGV2: the subject that goes, as the card that asked the «sí» showed it (MailSubject).
        subject = MailSubject.Of(subject, text);

        string input = ExternalJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("to", to);
            writer.WriteString("subject", subject);
            writer.WriteString("text", text);
            writer.WriteEndObject();
        }).GetRawText();
        effectBoundary.Cross(cancellationToken);
        ExternalProcessResult process = await RunPowerShellAsync(SendMailScript, input, cancellationToken)
            .ConfigureAwait(false);
        using JsonDocument response = ParseProcessJson(process);
        JsonElement root = response.RootElement;
        bool effect = root.TryGetProperty("effectObserved", out JsonElement observed)
            && observed.ValueKind == JsonValueKind.True;
        if (!IsOk(root))
            return effectBoundary.Failure(operation, effect ? "mail_delivery_not_verified" : "outlook_mail_send_failed", effect);
        JsonElement result = ExternalJson.Create(writer =>
        {
            writer.WriteStartObject(); writer.WriteNumber("version", 1);
            writer.WriteStartArray("sentTo");
            if (root.TryGetProperty("sentTo", out JsonElement sentTo) && sentTo.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement address in sentTo.EnumerateArray())
                {
                    writer.WriteStringValue(address.GetString());
                }
            }
            writer.WriteEndArray();
            writer.WriteString("subject", root.TryGetProperty("subject", out JsonElement sentSubject)
                && sentSubject.ValueKind == JsonValueKind.String ? sentSubject.GetString() : string.Empty);
            writer.WriteString("text", text);
            writer.WriteBoolean("sent", true);
            writer.WriteString("sentMessageId", Opaque("email", root.GetProperty("sentEntryId").GetString() ?? string.Empty));
            writer.WriteString("sentUtc", root.GetProperty("sentUtc").GetString());
            writer.WriteString("authority", "outlook_sent_postread");
            writer.WriteEndObject();
        });
        return ExternalJson.Success(operation, result, effect);
    }

    private async ValueTask<ExternalCapabilityReceipt> CalendarAsync(
        string operation,
        JsonElement arguments,
        bool create,
        ExternalEffectBoundary effectBoundary,
        CancellationToken cancellationToken)
    {
        if (_requireOutlookProfileProbe && !HasClassicOutlookProfile())
        {
            return ExternalJson.Failure(operation, "outlook_profile_not_configured");
        }
        // Renew al máximo (w5): a time that is not an exact instant threw, and came back «microsoft_desktop_adapter_failed»,
        // read as Outlook failing; a range the wrong way round was a bare code. Both say which argument and why, before
        // anything ran. A time with its own offset is that instant, taken in UTC.
        foreach (string name in (string[])["startUtc", "endUtc"])
        {
            if (!TryInstant(arguments, name, out _))
                return CalendarRefusal(operation, "calendar_time_not_exact", create, name,
                    $"{name} has no offset, so it names no exact time; write it in UTC with Z, like 2026-10-23T21:00:00Z");
        }
        TryInstant(arguments, "startUtc", out DateTimeOffset start);
        TryInstant(arguments, "endUtc", out DateTimeOffset end);
        if (end <= start)
        {
            return CalendarRefusal(operation, "calendar_range_invalid", create, "endUtc",
                "endUtc is not after startUtc");
        }
        // Renew al máximo (w8): Outlook keeps an appointment's times to the minute, so a create with seconds was saved,
        // failed its own post-read (outlook_calendar_postread_mismatch, with no event id) and a retry made a second one.
        if (create && (start.Ticks % TimeSpan.TicksPerMinute != 0 || end.Ticks % TimeSpan.TicksPerMinute != 0))
        {
            return CalendarRefusal(operation, "calendar_time_not_whole_minute", create,
                start.Ticks % TimeSpan.TicksPerMinute != 0 ? "startUtc" : "endUtc",
                "Outlook keeps an event's times to the minute; write them with :00 seconds");
        }
        if (end - start > TimeSpan.FromDays(366))
        {
            return CalendarRefusal(operation, "calendar_range_invalid", create, "endUtc",
                "the range is longer than 366 days; a shorter one, or several, is read");
        }
        // Feria 02-12 (causa 5): a request that starts nothing (the start greeting's read) never starts Outlook: closed, it
        // answers at once without PowerShell; open, the script only attaches to that one.
        bool attachOnly = StartsNothing.IsAsked;
        if (attachOnly && !_outlookOpen())
        {
            return ExternalJson.Failure(operation, "outlook_not_open");
        }
        string? title = create ? ExternalJson.RequiredString(arguments, "title") : null;
        string input = ExternalJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("action", create ? "create" : "list");
            if (attachOnly) writer.WriteBoolean("attachOnly", true);
            writer.WriteString("startUtc", start.ToString("O"));
            writer.WriteString("endUtc", end.ToString("O"));
            if (title is not null) writer.WriteString("title", title);
            writer.WriteEndObject();
        }).GetRawText();
        if (create)
        {
            effectBoundary.Cross(cancellationToken);
        }
        ExternalProcessResult process = await RunPowerShellAsync(CalendarScript, input, cancellationToken)
            .ConfigureAwait(false);
        using JsonDocument response = ParseProcessJson(process);
        bool effect = response.RootElement.TryGetProperty("effectObserved", out JsonElement observed)
            && observed.ValueKind == JsonValueKind.True;
        if (!IsOk(response.RootElement))
        {
            ExternalCapabilityReceipt failed = effectBoundary.Failure(
                operation, ErrorCode(response.RootElement, "outlook_calendar_operation_failed"), effect);
            // Renew al máximo (w8): an event saved whose read-back differs from what was asked exists: the failure
            // names it (its id and the times read), so it is not created a second time.
            return create && effect && response.RootElement.TryGetProperty("entryId", out JsonElement saved)
                && saved.ValueKind == JsonValueKind.String
                    ? failed with
                    {
                        Result = ExternalJson.Create(writer =>
                        {
                            writer.WriteStartObject(); writer.WriteNumber("version", 1);
                            writer.WriteString("eventId", Opaque("event", saved.GetString() ?? string.Empty));
                            foreach (string name in (string[])["title", "startUtc", "endUtc"])
                            {
                                if (response.RootElement.TryGetProperty(name, out JsonElement value)
                                    && value.ValueKind == JsonValueKind.String)
                                    writer.WriteString(name, value.GetString());
                            }
                            if (ModelAids.On(ModelAids.CalendarTimeNext))
                                writer.WriteString("next", "an event was created with the title and times read here, "
                                    + "which differ from those asked; creating it again makes a second event");
                            writer.WriteEndObject();
                        }),
                    }
                    : failed;
        }
        JsonElement result = create
            ? CalendarCreated(response.RootElement)
            : CalendarList(response.RootElement);
        return ExternalJson.Success(operation, result, effect);
    }

    private static bool HasClassicOutlookProfile()
    {
        using RegistryKey? profiles = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Office\16.0\Outlook\Profiles",
            writable: false);
        if (profiles?.GetSubKeyNames().Length is not > 0) return false;
        foreach (Process process in Process.GetProcessesByName("OUTLOOK"))
        {
            using (process)
            {
                string title = process.MainWindowTitle;
                if (title.Contains("Bienvenido", StringComparison.OrdinalIgnoreCase)
                    || title.Contains("Welcome to Microsoft Outlook", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
        }
        return true;
    }

    private static bool OutlookIsRunning()
    {
        Process[] running = Process.GetProcessesByName("OUTLOOK");
        foreach (Process process in running)
        {
            process.Dispose();
        }
        return running.Length > 0;
    }

    private async ValueTask<ExternalCapabilityReceipt> CreateDocumentAsync(
        string operation,
        JsonElement arguments,
        ExternalEffectBoundary effectBoundary,
        CancellationToken cancellationToken)
    {
        string format = ExternalJson.RequiredString(arguments, "format");
        if (format is not ("docx" or "xlsx"))
        {
            return ExternalJson.Failure(operation, "office_format_invalid");
        }
        string title = ExternalJson.RequiredString(arguments, "title");
        // Feria 2026-10-27: the body, one paragraph per line of each entry (blank lines left out); only Word has them.
        string[] paragraphs = arguments.TryGetProperty("paragraphs", out JsonElement paragraphsElement)
            && paragraphsElement.ValueKind == JsonValueKind.Array
            ? paragraphsElement.EnumerateArray()
                .SelectMany(item => (item.GetString() ?? string.Empty).ReplaceLineEndings("\n").Split('\n'))
                .Select(line => line.Trim()).Where(line => line.Length > 0).ToArray()
            : [];
        if (paragraphs.Length > 0 && format != "docx")
        {
            return ModelAids.On(ModelAids.WorkbookCellsNext)
                ? ExternalJson.Failure(operation, "office_paragraphs_docx_only") with { Result = WorkbookCells() }
                : ExternalJson.Failure(operation, "office_paragraphs_docx_only");
        }
        // A character XML cannot hold (a control character) would leave a file Office cannot open.
        if (!((string[])[title, .. paragraphs]).All(OfficePackage.XmlCanHold))
        {
            return ExternalJson.Failure(operation, "office_text_invalid_character");
        }
        string safeName = string.Concat(title.Select(character =>
            Path.GetInvalidFileNameChars().Contains(character) ? '_' : character)).Trim();
        // file.open shows it by this name and refuses one with «..» in it (a title ending in «...»).
        safeName = DotRuns.Replace(safeName, ".");
        safeName = safeName.Length == 0 ? "Documento" : safeName[..Math.Min(safeName.Length, 80)];
        // OFIC1: read before anything is written, so the file this call writes is never its own previous one.
        string? previous = ModelAids.On(ModelAids.DocumentNewFile) ? KeptUnderName(safeName, format) : null;
        effectBoundary.Cross(cancellationToken);
        Directory.CreateDirectory(_documentsRoot);
        if (new DirectoryInfo(_documentsRoot).LinkTarget is not null)
        {
            throw new IOException("Office root cannot be a link.");
        }
        string path = Path.Combine(_documentsRoot, safeName + "-" + Guid.NewGuid().ToString("N") + "." + format);
        byte[] package = OfficePackage.Create(format, title, paragraphs);
        await File.WriteAllBytesAsync(path, package, cancellationToken).ConfigureAwait(false);
        if (!File.Exists(path) || new FileInfo(path).Length <= 0
            || !OfficePackage.Verify(path, format, string.Join('\n', [title, .. paragraphs])))
        {
            return ExternalJson.Failure(operation, "office_document_create_not_verified", true);
        }
        string documentId = DocumentId(path);
        JsonElement result = ExternalJson.Create(writer =>
        {
            writer.WriteStartObject(); writer.WriteNumber("version", 1);
            writer.WriteString("documentId", documentId); writer.WriteString("format", format);
            writer.WriteString("title", title); writer.WriteString("name", Path.GetFileName(path));
            // Encargo 75 (U43): where the file really is, the mind's line says it («en C:\\…», mind.py _outcome).
            if (ModelAids.On(ModelAids.DocumentFullPath))
                writer.WriteString("fullPath", path);
            // OFIC1 (LIMITES fila 15, H-131): this file is new and no file written before was changed; the one with that
            // name, if any, is still where it was.
            if (ModelAids.On(ModelAids.DocumentNewFile))
            {
                writer.WriteBoolean("newFile", true);
                if (previous is not null)
                    writer.WriteString("previousFileKeptAt", previous);
                // What undoing this call is: this file, and only it, goes to the Recycle Bin (the call that asks the yes).
                string takeOut = Baxy.Kernel.Operations.WireNames.Call("filesystem.known.trash.named",
                    new System.Text.Json.Nodes.JsonObject { ["path"] = path });
                // OFIC2: said as what the person may ask («undo, remove, take back»), so the model that is asked that finds the
                // one call that does it, and none that writes into this file.
                writer.WriteString("next", "this file is new and no file written before was changed"
                    + (previous is null ? "" : ", the one with that name stays at previousFileKeptAt")
                    + "; if the person asks to undo, remove or take back what this call wrote: " + takeOut
                    + " moves this file to the Recycle Bin once the person says yes");
            }
            if (paragraphs.Length > 0)
            {
                writer.WriteNumber("paragraphCount", paragraphs.Length);
                writer.WriteNumber("wordCount", paragraphs.Sum(paragraph =>
                    paragraph.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length));
            }
            writer.WriteNumber("length", new FileInfo(path).Length);
            writer.WriteString("authority", "iso29500_ooxml_postread"); writer.WriteEndObject();
        });
        return ExternalJson.Success(operation, result, effectObserved: true);
    }

    /// <summary>
    /// OFIC1: the latest file of the documents' folder (by its last write) with this name in this format: the name
    /// alone, or the name, a dash and the 32 lower-case hex digits this call adds. Only the form is compared; null with
    /// none, or with no folder yet.
    /// </summary>
    private string? KeptUnderName(string safeName, string format) =>
        !Directory.Exists(_documentsRoot)
            ? null
            : new DirectoryInfo(_documentsRoot)
                .EnumerateFiles("*", SearchOption.TopDirectoryOnly)
                .Where(file => string.Equals(file.Extension, "." + format, StringComparison.OrdinalIgnoreCase)
                    && SameName(Path.GetFileNameWithoutExtension(file.Name), safeName))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Select(file => file.FullName)
                .FirstOrDefault();

    private static bool SameName(string stem, string safeName) =>
        string.Equals(stem, safeName, StringComparison.OrdinalIgnoreCase)
        || (stem.Length == safeName.Length + 33
            && stem.StartsWith(safeName + "-", StringComparison.OrdinalIgnoreCase)
            && stem[(safeName.Length + 1)..].All(char.IsAsciiHexDigitLower));

    /// <summary>
    /// Banco de entorno del NB (U44, 2 of 3: a table of products and prices sent as a workbook's paragraphs, refused bare,
    /// and the reply «Excel no acepta texto en formato de párrafos»). A workbook this call writes holds only its title; a
    /// table goes into the cells of a workbook open in the program this PC opens .xlsx files with (the open command
    /// Windows registers for the extension, AssocQueryString), which app.open finds by its program's file name. The
    /// refusal leads with that app.open call, a new blank workbook in front; with no program registered, it says so.
    /// </summary>
    private JsonElement WorkbookCells()
    {
        string? program = UserBrowserIdentityResolver.CommandExecutable(_associatedCommand(".xlsx")) is { } executable
            ? Path.GetFileName(executable)
            : null;
        const string Refused = "this call wrote nothing: a workbook it creates holds only its title, and paragraphs are "
            + "the text of a Word document (docx)";
        return ExternalJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            if (program is not null)
                writer.WriteString("xlsxProgram", program);
            writer.WriteString("next", program is null
                ? Refused + "; no program on this PC opens .xlsx files"
                : $"{Baxy.Kernel.Operations.WireNames.Call("app.open", new() { ["appId"] = program, ["newDocument"] = true, ["foreground"] = true, ["forControl"] = true })} "
                    + "opens a new blank workbook in the program this PC opens .xlsx files with, where a table's cells "
                    + "are typed (input_text_type, with input_key_press Tab between cells and Enter between rows) and "
                    + "saved with its own Save As; " + Refused);
            writer.WriteEndObject();
        });
    }

    private async ValueTask<ExternalCapabilityReceipt> ReadDocumentAsync(
        string operation,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        string documentId = ExternalJson.RequiredString(arguments, "documentId");
        string? path = Directory.Exists(_documentsRoot)
            ? Directory.EnumerateFiles(_documentsRoot, "*.*", SearchOption.TopDirectoryOnly)
                .Where(candidate => Path.GetExtension(candidate) is ".docx" or ".xlsx")
                .SingleOrDefault(candidate => string.Equals(DocumentId(candidate), documentId, StringComparison.Ordinal))
            : null;
        if (path is null)
        {
            return ExternalJson.Failure(operation, "office_document_not_resolved");
        }
        string format = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        string text = await Task.Run(() => OfficePackage.ReadText(path, format), cancellationToken)
            .ConfigureAwait(false);
        // Ronda final 8 (regla 3): a text cut at 256 000 characters says it was cut, and how long it is.
        int textLength = text.Length;
        if (text.Length > 256_000)
        {
            text = text[..256_000];
        }
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        JsonElement result = ExternalJson.Create(writer =>
        {
            writer.WriteStartObject(); writer.WriteNumber("version", 1);
            writer.WriteString("documentId", documentId); writer.WriteString("format", format);
            writer.WriteString("text", text); writer.WriteString("textSha256", sha256);
            if (textLength > text.Length)
            {
                writer.WriteBoolean("textTruncated", true);
                writer.WriteNumber("textLength", textLength);
            }
            writer.WriteString("authority", "iso29500_ooxml_snapshot"); writer.WriteEndObject();
        });
        return ExternalJson.Success(operation, result, effectObserved: false);
    }

    private async ValueTask<ExternalProcessResult> RunPowerShellAsync(
        string script,
        string input,
        CancellationToken cancellationToken) => await _runner.RunPowerShellAsync(
            script,
            [Convert.ToBase64String(Encoding.UTF8.GetBytes(input))],
            TimeSpan.FromSeconds(60),
            cancellationToken).ConfigureAwait(false);

    private static JsonDocument ParseProcessJson(ExternalProcessResult process)
    {
        string line = process.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault() ?? "{}";
        if (line.Length > 1024 * 1024)
        {
            throw new InvalidDataException("Microsoft adapter response exceeded its bound.");
        }
        return JsonDocument.Parse(line);
    }

    private static bool IsOk(JsonElement root) => root.TryGetProperty("ok", out JsonElement ok)
        && ok.ValueKind == JsonValueKind.True;

    // The cause the Outlook script named (its own codes only), or the operation's general failure.
    private static string ErrorCode(JsonElement root, string fallback) =>
        root.TryGetProperty("error", out JsonElement error) && error.ValueKind == JsonValueKind.String
            && error.GetString() is { Length: > 0 } code
            ? code
            : fallback;

    private static readonly System.Text.RegularExpressions.Regex ExplicitOffset = new(
        @"(?:[Zz]|[+-][0-9]{2}:?[0-9]{2})$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // An exact instant: a date and time that carries its offset (Z, or +hh:mm), in UTC.
    private static bool TryInstant(JsonElement arguments, string name, out DateTimeOffset instant)
    {
        string value = ExternalJson.RequiredString(arguments, name).Trim();
        instant = default;
        if (!ExplicitOffset.IsMatch(value)
            || !DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out DateTimeOffset parsed))
        {
            return false;
        }
        instant = parsed.ToUniversalTime();
        return true;
    }

    // A calendar call refused before anything ran: the argument, and (aid calendar_time_next) why, as a sentence.
    private static ExternalCapabilityReceipt CalendarRefusal(
        string operation, string code, bool create, string argument, string why) =>
        new(operation, false, false, ExternalJson.Create(writer =>
        {
            writer.WriteStartObject(); writer.WriteNumber("version", 1);
            writer.WriteString("argument", argument);
            if (ModelAids.On(ModelAids.CalendarTimeNext))
                writer.WriteString("next", why + (create ? "; no event was created" : "; no event was read"));
            writer.WriteEndObject();
        }), code);

    private static JsonElement CalendarCreated(JsonElement root)
    {
        string entryId = root.GetProperty("entryId").GetString() ?? string.Empty;
        return ExternalJson.Create(writer =>
        {
            writer.WriteStartObject(); writer.WriteNumber("version", 1);
            writer.WriteString("eventId", Opaque("event", entryId));
            writer.WriteString("title", root.GetProperty("title").GetString());
            WriteHereAndZone(writer, root);
            writer.WriteString("authority", "outlook_mapi_postread"); writer.WriteEndObject();
        });
    }

    // Banco de uso 05-11 (F12): «14:20Z» was said as «2:20 PM» with this PC at UTC-3: the script's conversion is right
    // (Outlook's Start is local time, and it writes the UTC of it) and the model read the UTC out as the hour. The hour here
    // comes first, at that instant's own offset: a date past a daylight change keeps its own, which the offset of today would
    // not. With its weekday, a fact the model got wrong by itself (measured: «el sábado 6» for a Friday, 2 of 2; with it, 2 of 2
    // right).
    // PAN6 (puerta INT35, u121-B11): with the UTC instant beside it the model still told the UTC as the hour (4 to 8 of
    // 10 as unrelated texts of the prompt moved), so each event says one hour, its own, and its zone apart; nothing reads
    // the UTC back from this result (calendar.event.create takes its own startUtc from the person's words).
    private static void WriteHereAndZone(Utf8JsonWriter writer, JsonElement item)
    {
        string? start = item.GetProperty("startUtc").GetString();
        string? end = item.GetProperty("endUtc").GetString();
        WriteHourHere(writer, "startLocal", start);
        WriteHourHere(writer, "endLocal", end);
        if (DateTimeOffset.TryParse(start, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset instant))
            writer.WriteString("zone", "UTC" + instant.ToLocalTime().ToString("zzz", CultureInfo.InvariantCulture));
    }

    // An instant that does not read says no hour rather than an empty one.
    private static void WriteHourHere(Utf8JsonWriter writer, string name, string? utc)
    {
        if (DateTimeOffset.TryParse(utc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset instant))
            writer.WriteString(name, instant.ToLocalTime().ToString("dddd yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
    }

    private static JsonElement CalendarList(JsonElement root) => ExternalJson.Create(writer =>
    {
        writer.WriteStartObject(); writer.WriteNumber("version", 1);
        writer.WriteStartArray("events");
        if (root.TryGetProperty("events", out JsonElement events) && events.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in events.EnumerateArray().Take(200))
            {
                writer.WriteStartObject();
                writer.WriteString("eventId", Opaque("event", item.GetProperty("entryId").GetString() ?? string.Empty));
                writer.WriteString("title", item.GetProperty("title").GetString());
                WriteHereAndZone(writer, item);
                writer.WriteEndObject();
            }
        }
        writer.WriteEndArray();
        if (root.TryGetProperty("unreadCount", out JsonElement unread) && unread.ValueKind == JsonValueKind.Number
            && unread.GetInt32() > 0)
            writer.WriteNumber("unreadAppointments", unread.GetInt32());
        if (root.TryGetProperty("truncated", out JsonElement truncated) && truncated.ValueKind == JsonValueKind.True)
            writer.WriteBoolean("truncatedAt200", true);
        // Encargo 65: the application whose calendar this is (NativeTurnLoop weighs it against the tabs the person names:
        // «en el Calendar de Google…» read Outlook's).
        writer.WriteString("readFrom", "Outlook");
        writer.WriteString("authority", "outlook_mapi_snapshot"); writer.WriteEndObject();
    });

    private static JsonElement EmailResult(JsonElement root, bool replied, string? replyText) =>
        ExternalJson.Create(writer =>
        {
            writer.WriteStartObject(); writer.WriteNumber("version", 1);
            writer.WriteString("messageId", Opaque("email", root.GetProperty("entryId").GetString() ?? string.Empty));
            writer.WriteString("subject", root.GetProperty("subject").GetString());
            writer.WriteString("sender", root.GetProperty("sender").GetString());
            WriteHourHere(writer, "receivedLocal", root.GetProperty("receivedUtc").GetString());
            writer.WriteString("receivedUtc", root.GetProperty("receivedUtc").GetString());
            string? body = root.GetProperty("body").GetString();
            writer.WriteString("body", body);
            // Ronda final 8 (regla 3): a body cut (at 6 000 characters since the ronda 44) says it was cut, and how long it is.
            if (root.TryGetProperty("bodyLength", out JsonElement length) && length.TryGetInt32(out int whole)
                && whole > (body?.Length ?? 0))
            {
                writer.WriteBoolean("bodyTruncated", true);
                writer.WriteNumber("bodyLength", whole);
            }
            if (replied)
            {
                writer.WriteString("sentMessageId", Opaque("email", root.GetProperty("sentEntryId").GetString() ?? string.Empty));
                writer.WriteString("sentUtc", root.GetProperty("sentUtc").GetString());
                writer.WriteString("replyTextSha256", Convert.ToHexStringLower(SHA256.HashData(
                    Encoding.UTF8.GetBytes(replyText ?? string.Empty))));
            }
            // Encargo 65 (cosecha F2): a request for the newest mail of one sender in a webmail read this one mail of
            // Outlook's, and the answer said there was no mail from that sender. What it read is said where the model reads: the
            // application (readFrom), the account whose Inbox it is, and that it is that newest mail alone
            // (NativeTurnLoop weighs readFrom against the windows and tabs the person's words name).
            if (!replied)
            {
                writer.WriteString("readFrom", "Outlook");
                if (root.TryGetProperty("account", out JsonElement account)
                    && account.GetString() is { Length: > 0 } store)
                {
                    writer.WriteString("account", store);
                }

                writer.WriteString("covers", ReadCovers);
            }
            writer.WriteString("authority", replied
                ? "outlook_mapi_sent_postread" : "outlook_mapi_latest_snapshot");
            writer.WriteEndObject();
        });

    private static string DocumentId(string path) => Opaque(
        "document",
        Path.GetFullPath(path).ToUpperInvariant());

    private static string Opaque(string prefix, string value) => prefix + "_"
        + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..24];
}

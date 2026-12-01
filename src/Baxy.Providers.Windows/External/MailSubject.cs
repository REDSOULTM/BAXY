namespace Baxy.Providers.Windows.External;

/// <summary>
/// The subject a mail BAXY sends goes with (MicrosoftAccountAdapter's email.send, DesktopMessagingAdapter's test mail).
/// MSGV2 (RVMSGV2): the card that asks the person's «sí» shows it from here, so it says the subject that goes, not a
/// description of how one is made.
/// </summary>
public static class MailSubject
{
    /// <summary>email.send's subject: the one given, trimmed; with none, the one its text's first line gives
    /// (<see cref="FromText"/>).</summary>
    public static string Of(string? given, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (given?.Trim() is { Length: > 0 } subject)
        {
            return subject;
        }

        return FromText(text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? text);
    }

    /// <summary>The subject a mail takes from its text's opening when none is given: the text itself up to 78
    /// characters, else its first 75 and «…». The cut never falls between the two halves of a character (an emoji): one
    /// half alone went out as «�» in the subject.</summary>
    public static string FromText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Length <= 78 ? text : text[..(char.IsHighSurrogate(text[74]) ? 74 : 75)] + "…";
    }
}

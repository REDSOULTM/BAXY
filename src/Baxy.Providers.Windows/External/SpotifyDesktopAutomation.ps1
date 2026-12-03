param(
    [Parameter(Mandatory=$true)][string]$TitleBase64,
    [ValidateSet('exact','query')][string]$Mode='exact',
    # SP2 (tandas n3 del notebook: three searches killed at the adapter's 65 s with nothing said, «spotify_uia_adapter_failed»):
    # the adapter's budget for this run less its margin, in ms (0: none). Every wait ends by it, nothing is searched or
    # pressed after it, and a run it stops says its stage and the time of each stage instead of dying unheard.
    [int]$DeadlineMs=0
)
$ErrorActionPreference='Stop'
# MUSIC1769: the adapter decodes stdout as UTF-8; PowerShell 5.1 otherwise writes the console code page and
# non-ASCII titles arrive as U+FFFD.
[Console]::OutputEncoding=[System.Text.UTF8Encoding]::new($false)
Add-Type -AssemblyName UIAutomationClient
$nativeSource=@'
using System;
using System.Runtime.InteropServices;
public static class BaxySpotifyNative
{
    // BAXY's input mark (BaxyInputMark.cs): the pause detector and the live harness tell BAXY's input by it.
    static readonly UIntPtr Mark=new UIntPtr(0x42415859u);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x,int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags,uint x,uint y,uint data,UIntPtr extra);
    // Row C3 (FlaUI's Mouse.cs): with the buttons swapped (SM_SWAPBUTTON), LEFTDOWN arrives as a right click.
    public static uint[] LeftButtonEvents(bool swapped)
    {
        return swapped ? new uint[] { 0x0008u, 0x0010u } : new uint[] { 0x0002u, 0x0004u };
    }
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr handle);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr handle);
    public static void Click(int x,int y)
    {
        if(!SetCursorPos(x,y))throw new InvalidOperationException("SetCursorPos failed.");
        uint[] left=LeftButtonEvents(GetSystemMetrics(23)!=0);
        mouse_event(left[0],0,0,0,Mark);mouse_event(left[1],0,0,0,Mark);
    }
    [StructLayout(LayoutKind.Sequential)] public struct Box { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr handle,out Box box);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr handle,uint command);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr handle,int index);
    [DllImport("user32.dll")] static extern bool GetLayeredWindowAttributes(IntPtr handle,out uint key,out byte alpha,out uint flags);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr handle,out uint process);
    [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr handle,int attribute,out int value,int size);
    [DllImport("dwmapi.dll",EntryPoint="DwmGetWindowAttribute")] static extern int DwmGetWindowFrame(IntPtr handle,int attribute,out Box value,int size);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    // What a window draws: its frame without the invisible resize borders (a maximized window's rectangle reaches 8 px
    // past the screen, on the PC), cut to the screens.
    static bool Frame(IntPtr handle,out Box box)
    {
        if(DwmGetWindowFrame(handle,9,out box,16)!=0&&!GetWindowRect(handle,out box))return false;
        int left=GetSystemMetrics(76), top=GetSystemMetrics(77);
        box=new Box{Left=Math.Max(box.Left,left),Top=Math.Max(box.Top,top),Right=Math.Min(box.Right,left+GetSystemMetrics(78)),Bottom=Math.Min(box.Bottom,top+GetSystemMetrics(79))};
        return box.Right>box.Left&&box.Bottom>box.Top;
    }
    // TZ-SP (tandas z1/z2 del notebook; el PC): the client draws its page only while some part of its window shows. A
    // window above it that covers all of it is told apart from one the search did not reach. Pure over rectangles.
    public static bool Covers(Box window,Box[] above)
    {
        var rest=new System.Collections.Generic.List<Box>{window};
        foreach(Box cover in above)
        {
            var next=new System.Collections.Generic.List<Box>();
            foreach(Box part in rest)
            {
                if(cover.Right<=part.Left||cover.Left>=part.Right||cover.Bottom<=part.Top||cover.Top>=part.Bottom){next.Add(part);continue;}
                if(cover.Top>part.Top)next.Add(new Box{Left=part.Left,Top=part.Top,Right=part.Right,Bottom=cover.Top});
                if(cover.Bottom<part.Bottom)next.Add(new Box{Left=part.Left,Top=cover.Bottom,Right=part.Right,Bottom=part.Bottom});
                int top=Math.Max(part.Top,cover.Top), bottom=Math.Min(part.Bottom,cover.Bottom);
                if(cover.Left>part.Left)next.Add(new Box{Left=part.Left,Top=top,Right=cover.Left,Bottom=bottom});
                if(cover.Right<part.Right)next.Add(new Box{Left=cover.Right,Top=top,Right=part.Right,Bottom=bottom});
            }
            rest=next;
            if(rest.Count==0)return true;
        }
        return false;
    }
    // The processes of the shown, opaque windows above the window that together cover all of it, or "" when some part
    // of it shows. Read in physical pixels; a layered window that is not fully opaque never covers.
    public static string CoveredBy(IntPtr handle)
    {
        IntPtr previous=SetThreadDpiAwarenessContext(new IntPtr(-4));
        try
        {
            Box window;
            if(!Frame(handle,out window))return "";
            var above=new System.Collections.Generic.List<Box>();
            var names=new System.Collections.Generic.List<string>();
            uint own;GetWindowThreadProcessId(handle,out own);
            for(IntPtr other=GetWindow(handle,3);other!=IntPtr.Zero;other=GetWindow(other,3))
            {
                int cloaked;Box box;uint process;
                if(!IsWindowVisible(other)||IsIconic(other)||!Frame(other,out box))continue;
                if(box.Right<=window.Left||box.Left>=window.Right||box.Bottom<=window.Top||box.Top>=window.Bottom)continue;
                if(GetWindowThreadProcessId(other,out process)==0||process==own)continue;
                if(DwmGetWindowAttribute(other,14,out cloaked,4)==0&&cloaked!=0)continue;
                if((GetWindowLong(other,-20)&0x80000)!=0){uint key,flags;byte alpha;if(!GetLayeredWindowAttributes(other,out key,out alpha,out flags)||(flags&1)!=0||((flags&2)!=0&&alpha<255))continue;}
                above.Add(box);
                string name="";try{name=System.Diagnostics.Process.GetProcessById((int)process).ProcessName;}catch{}
                if(name!=""&&!names.Contains(name))names.Add(name);
            }
            return Covers(window,above.ToArray())?(names.Count>0?string.Join("+",names):"?"):"";
        }
        finally{if(previous!=IntPtr.Zero)SetThreadDpiAwarenessContext(previous);}
    }
}
'@
Add-Type -TypeDefinition $nativeSource
$title=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($TitleBase64))
$effect=$false
$stage='started'
$startedAt=Get-Date
$hardEnd=if($DeadlineMs -gt 0){$startedAt.AddMilliseconds($DeadlineMs)}else{[DateTime]::MaxValue}
$timings=''
function Add-BaxySpotifyMark([string]$Label=$script:stage){$script:timings+=('{0}={1};' -f $Label,[int]((Get-Date)-$startedAt).TotalMilliseconds)}
function InvokeElement([Windows.Automation.AutomationElement]$element){
    # SP (the PC, cold client, «lo-fi para estudiar»: two clicks at the centre of «Reproducir Lo-Fi Focus…» left no
    # trace in 15 s, twice; the control's InvokePattern played it at once, 4 of 4 with cold and warm clients): the
    # control's own action first, which also leaves the person's pointer where it was, and a click at its centre only
    # for a control that has none. SP2: never a press after the deadline.
    if((Get-Date) -ge $hardEnd){throw 'spotify_deadline_reached'}
    $pattern=$null
    if($element.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern,[ref]$pattern)){
        ([Windows.Automation.InvokePattern]$pattern).Invoke()
        return
    }
    $rect=$element.Current.BoundingRectangle
    if(-not $element.Current.IsOffscreen -and $rect.Width -gt 0 -and $rect.Height -gt 0){
        [BaxySpotifyNative]::Click([int]($rect.Left+$rect.Width/2),[int]($rect.Top+$rect.Height/2))
        return
    }
    throw 'spotify_element_not_actionable'
}
# Renew al máximo (rendimiento): the discovery, search page, detail and playback waits looked every 300-500 ms, so
# each found what it waited for up to that late; they look every 100 ms now, with the same horizons and conditions.
$pollMs=100
function Wait-BaxyPoll([DateTime]$Deadline,[int]$IntervalMilliseconds){
    if($hardEnd -lt $Deadline){$Deadline=$hardEnd}
    $remaining=$Deadline-(Get-Date)
    if($remaining.TotalMilliseconds -le 0){return $false}
    $delay=[Math]::Max(
        1,
        [Math]::Min(
            $IntervalMilliseconds,
            [int][Math]::Ceiling($remaining.TotalMilliseconds)))
    Start-Sleep -Milliseconds $delay
    return $true
}
function Confirm-BaxySpotifyForeground([IntPtr]$Handle){
    # A press is a physical click at the control's screen coordinates: it must
    # land on Spotify, never on whatever window came to the front meanwhile.
    if([BaxySpotifyNative]::GetForegroundWindow() -eq $Handle){return $true}
    [void][BaxySpotifyNative]::SetForegroundWindow($Handle)
    $foregroundDeadline=(Get-Date).AddMilliseconds(250)
    do {
        if([BaxySpotifyNative]::GetForegroundWindow() -eq $Handle){return $true}
    } while((Wait-BaxyPoll $foregroundDeadline 25))
    return $false
}
function Fold([string]$value){
    # Lower case, accents dropped, every run of what is not a letter or a digit one space («Lo-Fi» is «lo fi»). Two
    # regular expressions over the string: the former loop of PowerShell over each character, run for every element
    # of every poll, was most of the time of a poll (revisión 2 de la ronda 24).
    if(-not $value){return ''}
    $bare=[regex]::Replace($value.Normalize([Text.NormalizationForm]::FormD),'\p{Mn}','')
    return ([regex]::Replace($bare,'[^\p{L}\p{Nd}]+',' ')).Trim().ToLowerInvariant()
}
# The label of the client's now-playing control in the languages of the product, from the client's own language files
# (i18n/*.json in Apps/xpui.spa, playback-control.now-playing-label): es-419, es-AR, es-MX «Estás escuchando: {0} de {1}»,
# es «Sonando: {0} de {1}», en and en-GB «Now playing: {0} by {1}». With its colon, raw: folded, «Now playing view» (a
# button of the English client) would read as a line.
$script:BaxySpotifyPlayingLabel=[regex]('^(?:Est'+[char]0x00E1+'s escuchando|Sonando|Now playing):\s')
function Get-BaxySpotifyPauseName([string]$PlayName){
    # Spotify relabels a play control while its context plays: «reproducir X»
    # becomes «pausar X» (and «play X» «pause X»).
    foreach($pair in @(@('reproducir','pausar'),@('play','pause'))){
        if($PlayName -eq $pair[0]){return $pair[1]}
        if($PlayName.StartsWith($pair[0]+' ')){return $pair[1]+$PlayName.Substring($pair[0].Length)}
    }
    return ''
}
function Test-BaxySpotifyNear($Rect,$Anchor){
    return [Math]::Abs(($Rect.Left+$Rect.Width/2)-($Anchor.Left+$Anchor.Width/2)) -le 48 -and [Math]::Abs(($Rect.Top+$Rect.Height/2)-($Anchor.Top+$Anchor.Height/2)) -le 48
}
# The client's now-playing line («<title> de <artist>», folded) is the asked title when its title part is the title,
# whole, and, when a result card named its artist, that artist follows « de » («by» in an English client). One rule
# before the press (already playing) and after it (verified).
function Test-BaxySpotifyNowPlayingIs([string]$Playing,[string]$Title,[string]$Identity){
    ($Playing -eq $Title -or $Playing.StartsWith($Title+' de ') -or $Playing.StartsWith($Title+' by ')) -and (-not $Identity -or $Playing.Contains(' de '+$Identity) -or $Playing.Contains(' by '+$Identity))
}
# What plays, folded, from an element's raw name; empty when it is not the now-playing control's (uso-110: read only as
# «Estás escuchando:», a client in English or in Spain's Spanish never showed a line, so no press could be verified). The
# loops over a whole snapshot ask the label first: a call per element is most of a poll.
function Get-BaxySpotifyPlayingLine([string]$Name){
    $label=$script:BaxySpotifyPlayingLabel.Match($Name)
    if($label.Success){return Fold($Name.Substring($label.Length))}
    return ''
}
# The client among its processes with a window (uso-110, read live): a client not answering leaves one small process per
# «spotify:» launched, each with a dialog of its own («not responding»), 34 MB against the client's hundreds; the first
# with a window was one of them, so the client never came to the front. The one that holds the most memory is the client.
function Select-BaxySpotifyClientProcess($Processes){
    return $Processes|Where-Object {$_.MainWindowHandle -ne 0}|Sort-Object WorkingSet64 -Descending|Select-Object -First 1
}
# A play control of that title («reproducir <title>», «play <title>», folded), alone or followed by more of its name.
function Test-BaxySpotifyPlaysTitle([string]$Name,[string]$Title){
    foreach($word in @('reproducir','play')){if($Name -eq ($word+' '+$Title) -or $Name.StartsWith($word+' '+$Title+' ')){return $true}}
    return $false
}
function Test-BaxySpotifyPlaybackVerified([string]$Mode,[bool]$Pause,[bool]$IdentityMatches,[string]$Observed,[string]$Before,[bool]$PauseBefore,[bool]$SelectedFlipped){
    if($Mode -ne 'query'){return $IdentityMatches -and $Pause}
    if(-not $Pause -or $Observed -eq ''){return $false}
    # Heldout t17 (v3i/v3j): a client restored paused on the very track the
    # chosen result starts with. «Now playing changed» alone can never hold
    # there, so two other observations also prove this press started playback:
    # the pressed control now reads as its pause label, or the client showed a
    # loaded track with no Pause control before the press and shows Pause now.
    return $Observed -ne $Before -or $SelectedFlipped -or ($Before -ne '' -and -not $PauseBefore)
}
function Get-BaxySpotifyPressedResult([string]$PressedName,[string]$Card){
    # The search result the press chose, folded: the name after the play word of a named control («reproducir
    # reggaeton mix» -> «reggaeton mix»), and the result card a bare «reproducir» stands in (its name and its link).
    $name=''
    foreach($word in @('reproducir','play')){
        if($PressedName.StartsWith($word+' ')){$name=$PressedName.Substring($word.Length+1);break}
    }
    return (@($name,$Card)|Where-Object {$_})-join ' '
}
function Test-BaxySpotifyPlayingRelatesTo([string]$Pressed,[string[]]$Seen){
    # Whether what plays (the now-playing line or the window title, folded) shares a word with the result that was
    # pressed: a word of four letters or more of the result as a word of what plays or the start of one
    # («prisionero» in «prisioneros»); a result with no such word, all of its words («ac dc», «u2»). Nothing pressed
    # or nothing seen relates to nothing. BAXY Renew audit 2026-10-15 (S7): it compares what was pressed with what was
    # observed, never with the request; a playback told started by it says so in the receipt
    # (playbackEvidence «resumed_track_shares_word_prefix_with_pressed_result»), so the comparison's tolerance of
    # prefixes is not hidden.
    $resultWords=@(($Pressed -split ' ')|Where-Object {$_})
    $seenWords=@(foreach($line in @($Seen|Where-Object {$_})){($line -split ' ')|Where-Object {$_}})
    if($resultWords.Count -eq 0 -or $seenWords.Count -eq 0){return $false}
    $long=@($resultWords|Where-Object {$_.Length -ge 4})
    if($long.Count -gt 0){
        foreach($term in $long){foreach($word in $seenWords){if($word.StartsWith($term)){return $true}}}
        return $false
    }
    foreach($term in $resultWords){if($term -notin $seenWords){return $false}}
    return $true
}
function Get-BaxySpotifyQueryEvidence([bool]$Pause,[string]$Observed,[string]$Before,[bool]$PauseBefore,[bool]$SelectedFlipped,[string]$Pressed,[string[]]$Seen){
    # Ronda 19 (t2-c01 T1 «pone los bunkers en spotify pa estudiar»: the client had a lo-fi track loaded in pause, the
    # press only resumed it and that was told as the search played). What a query-mode press proves:
    # «none»: nothing plays by this press yet.
    # «resumed»: the only evidence is that the track the client already had loaded plays again, and nothing ties it
    # to the pressed result: it cannot be told apart from a press that missed the result, so it is not confirmed.
    # Any other value: the press started playback, named by the observation that showed it (the receipt's
    # playbackEvidence, BAXY Renew audit 2026-10-15, S7): «now_playing_changed», «pressed_control_reads_pause», or
    # «resumed_track_shares_word_prefix_with_pressed_result» (Test-BaxySpotifyPlayingRelatesTo; heldout t17: a client
    # restored paused on the very track the chosen result starts with).
    if(-not (Test-BaxySpotifyPlaybackVerified 'query' $Pause $false $Observed $Before $PauseBefore $SelectedFlipped)){return 'none'}
    if($Observed -ne $Before){return 'now_playing_changed'}
    if($SelectedFlipped){return 'pressed_control_reads_pause'}
    if(Test-BaxySpotifyPlayingRelatesTo $Pressed $Seen){return 'resumed_track_shares_word_prefix_with_pressed_result'}
    return 'resumed'
}
function Test-BaxySpotifyRepress([int]$Presses,[double]$SincePressMilliseconds,[bool]$Pause,[bool]$PauseBefore,[string]$Observed,[string]$Before,[bool]$SelectedFlipped,[bool]$ControlStillPlayable){
    # One bounded re-press, only when the first press left no trace at all: the
    # same control still offers play at the same place, the pause state and the
    # now-playing identity are exactly as before the press.
    return $Presses -eq 1 -and $SincePressMilliseconds -ge 5000 -and $ControlStillPlayable -and -not $SelectedFlipped -and $Pause -eq $PauseBefore -and $Observed -eq $Before
}
function Test-BaxySpotifyPressIgnored([int]$Presses,[double]$SinceRepressMilliseconds,[bool]$Pause,[bool]$PauseBefore,[string]$Observed,[string]$Before,[bool]$SelectedFlipped){
    # Tanda t4-r6 «cumbia mientras»: 15 s of postread for a press the client
    # never took. Once the bounded re-press is spent and four more seconds show
    # no trace at all (the pause state, the now-playing identity and the pressed
    # control exactly as before the first press), the wait ends as unverified
    # instead of running out the horizon. Any trace keeps the full horizon.
    return $Presses -ge 2 -and $SinceRepressMilliseconds -ge 4000 -and -not $SelectedFlipped -and $Pause -eq $PauseBefore -and $Observed -eq $Before
}
# M169 (v5a-devG/devI «salsa», «Soda Stereo», «reggaetón», «música para cocinar»:
# 19 of 43 searches ended in spotify_exact_result_not_found after the whole 12 s
# with not one playable control on the page). A client whose accessibility tree
# is still being built exposes the top bar (the search combo) seconds before the
# page under it: the cold traces read 25-340 elements and no «Reproducir…» for
# 4-6 s, then about 1 000.
function Test-BaxySpotifyContentExposed([bool]$ColdStart,[bool]$PlayableSeen){
    # Discovery may end on the combo alone only for a client that was already
    # up; a client this request launched also waits (inside the same discovery
    # horizon) for its page to expose a playable control before searching.
    return -not $ColdStart -or $PlayableSeen
}
function Test-BaxySpotifyResearch([int]$Searches,[double]$SinceSearchMilliseconds){
    # One bounded re-issue of the same search URI, only when eight seconds after
    # the first one the page still shows nothing to play (it is asked only then).
    # Nothing was pressed yet, so re-navigating can never repeat an effect.
    return $Searches -eq 1 -and $SinceSearchMilliseconds -ge 8000
}
function Get-BaxySpotifyRowKey($Row){
    # X3 (tandas n1/n2 del notebook, t1-c07, t2-c01, t4-c01: 7 of 8 searches «spotify_exact_result_not_found» after
    # the whole 20 s and a re-issued search; the only success, by its timing, read no page before: its box held the query,
    # so nothing was set aside): Spotify keeps an element across searches and changes it (PC pr8/pr9: the filter
    # chips keep their runtime ids on the next search, in another order), so a runtime id alone set aside the
    # results of this search drawn on reused elements. What an element of the page before is: the same element
    # still showing the same name.
    return [string]$Row.Id+'|'+[string]$Row.Fold
}
function Get-BaxySpotifyPageBefore([string]$ValueBefore,[string]$Query,[string[]]$Keys){
    # SP (tandas fin1/fin2, t1-c07 «pon lo-fi para estudiar en spotify plis», t2-c01 «pone los bunkers en spotify pa
    # estudiar», cold client): the search box holds the query about 1.3 s after the search URI while the page under it
    # is still the one shown before (Home, «reproducir descubrimiento semanal»); the search page replaces it 2-4 s
    # later. fin2 pressed a control of that page as it was torn down (spotify_element_not_actionable, «no pude
    # confirmar si se hizo»); fin1 looked a moment later and played the result. The elements of the page shown before
    # the search, as they showed then (Get-BaxySpotifyRowKey), are never a result of it, unless that page already was
    # this search: its box already held the query.
    $set=New-Object 'System.Collections.Generic.HashSet[string]'
    if($ValueBefore -ne $Query){foreach($key in $Keys){if($key -and -not $key.StartsWith('|')){[void]$set.Add($key)}}}
    return ,$set
}
function Select-BaxySpotifySearchResult($Rows,$PageBefore,[string]$Mode,[string]$Title,$SearchRect,$WindowRect){
    # What one snapshot of the search page offers (rows of Get-BaxySpotifySnapshot, names folded): the play control,
    # the card titled as the query with its identity link, and whether the search answered. Rows of the page shown
    # before the search (Get-BaxySpotifyPageBefore) are never a result.
    $results=@(foreach($row in $Rows){if(-not $PageBefore.Contains((Get-BaxySpotifyRowKey $row))){$row}})
    $button=[Windows.Automation.ControlType]::Button
    $playCandidate=$null
    $playCandidateLeft=[double]::PositiveInfinity
    # SP3: how many play controls of this search passed those filters (the detail of a search that picked nothing).
    # DIAX7: and which (Get-BaxySpotifyRowKey), to tell a page that stopped drawing.
    $shown=0
    $shownKeys=New-Object 'System.Collections.Generic.List[string]'
    foreach($element in $results){try{
        if($element.Type -ne $button -or $element.Offscreen){continue}
        $rect=$element.Rect
        $name=$element.Fold
        $matches=if($Mode -eq 'query'){$name.StartsWith('reproducir ') -or $name.StartsWith('play ')}else{Test-BaxySpotifyPlaysTitle $name $Title}
        if(-not ($rect.Width -gt 0 -and $rect.Height -gt 0 -and $matches -and $rect.Top -gt ($SearchRect.Top+20) -and $rect.Top -lt ($SearchRect.Top+600) -and $rect.Left -ge $WindowRect.Left -and $rect.Right -le $WindowRect.Right)){continue}
        $shown++
        $shownKeys.Add((Get-BaxySpotifyRowKey $element))
        # BAXY Renew audit 2026-10-15 (S1): both modes take the first of these controls by position, the leftmost; the
        # query mode plays the first result of Spotify's own search for the text it was given, and no result is ranked
        # by the words it shares with that text (the receipt says which control was pressed and what plays).
        if($rect.Left -lt $playCandidateLeft){$playCandidate=$element;$playCandidateLeft=$rect.Left}
    }catch{}}
    $candidate=$null
    $candidateTop=[double]::PositiveInfinity
    $candidateIdentity=''
    # Results span the client content width independently of the centered
    # search box.  Bound candidates to the visible window instead of an old
    # search-box-relative column, which rejected valid results on wide layouts.
    foreach($element in $results){try{$rect=$element.Rect;$name=$element.Fold;if(-not $element.Offscreen -and $rect.Width -gt 0 -and $rect.Height -gt 0 -and $name -eq $Title -and $rect.Top -gt ($SearchRect.Top+20) -and $rect.Top -lt ($SearchRect.Top+600) -and $rect.Left -ge $WindowRect.Left -and $rect.Right -le $WindowRect.Right -and $rect.Top -lt $candidateTop){$candidate=$element;$candidateTop=$rect.Top}}catch{}}
    if($null -ne $candidate){
        # The leading result card labels its play button only as "Play" /
        # "Reproducir".  Bind that generic button to the exact-title card by
        # containment and prefer it over same-title covers in the song list.
        # X3: the card titled as the query is of this search, and so is what it
        # contains, even an element Spotify reused with the same name (its bare
        # «reproducir»).
        $candidateRect=$candidate.Rect
        foreach($element in $Rows){try{$rect=$element.Rect;$name=$element.Fold;if($element.Type -eq [Windows.Automation.ControlType]::Hyperlink -and $name -and $name -ne $Title -and $rect.Left -ge $candidateRect.Left -and $rect.Right -le $candidateRect.Right -and $rect.Top -ge $candidateRect.Top -and $rect.Bottom -le $candidateRect.Bottom){$candidateIdentity=$name;break}}catch{}}
        foreach($element in $Rows){try{$rect=$element.Rect;$name=$element.Fold;if($element.Type -eq $button -and -not $element.Offscreen -and $rect.Width -gt 0 -and $rect.Height -gt 0 -and $name -in @('reproducir','play') -and $rect.Left -ge $candidateRect.Left -and $rect.Right -le $candidateRect.Right -and $rect.Top -ge $candidateRect.Top -and $rect.Bottom -le $candidateRect.Bottom){$playCandidate=$element;break}}catch{}}
    }
    return [pscustomobject]@{Play=$playCandidate;Card=$candidate;Identity=$candidateIdentity;Shown=$shown;Keys=($shownKeys -join ',')}
}
function Get-BaxySpotifySearchLook($Rows,$PageBefore,[string]$Mode,[string]$Title,$SearchRect,$WindowRect,[string]$CandidateBefore,[double]$StableMs){
    # One look at the search page: what it offers (Select-BaxySpotifySearchResult) and whether it is this search's page.
    # BAXY Renew audit 2026-10-15 (S1; read on the notebook's client): the results page is the one whose content group
    # the client names «Spotify – Buscar» («Spotify – Search» in English; Home is «Spotify - Reproductor web: …»). Until
    # it shows, play controls are not results: a cold client draws Home and library rows after the page before was read
    # (fin2: «reproducir descubrimiento semanal»). Uso real («los Bunkers» after «búnkers»): with the box already holding
    # the query no page before is set aside, and the leftmost play control in the window was the library sidebar's
    # «Reproducir Tus Me Gusta». Results are bound to the results page's own view when it shows (the sidebar is outside it).
    $resultsGroup=@($Rows|Where-Object {$_.Type -eq [Windows.Automation.ControlType]::Group -and $_.Fold -in @('spotify buscar','spotify search')})[0]
    $resultsRect=if($null -ne $resultsGroup -and $resultsGroup.Rect.Width -gt 0){$resultsGroup.Rect}else{$WindowRect}
    $choice=Select-BaxySpotifySearchResult $Rows $PageBefore $Mode $Title $SearchRect $resultsRect
    # The play controls of this search it showed (Keys) and whether the one it would press is named as one of the page
    # before: a row of that page drawn again under another runtime id.
    # Feria 02-12 (notebook, live: «Reproducir» of the card titled as asked, its results at 3 s, waited 20 s): a bare play
    # control bound to the card titled as the request is of this search as the card is (X3), whatever bare «Reproducir»
    # the page before had (another card's, the player's). Revisión a ciegas: only a card the page before did not show
    # titled the same (Home drawn again under new ids shows its own card titled as the request: that bare control is
    # of the page before, and is checked as any other).
    $namedBefore=$false
    $cardsBare=$null -ne $choice.Play -and $null -ne $choice.Card -and $choice.Play.Fold -in @('reproducir','play')
    if($cardsBare){foreach($key in $PageBefore){if($key.Substring($key.IndexOf('|')+1) -eq $choice.Card.Fold){$cardsBare=$false;break}}}
    if($null -ne $choice.Play -and -not $cardsBare){foreach($key in $PageBefore){if($key.Substring($key.IndexOf('|')+1) -eq $choice.Play.Fold){$namedBefore=$true;break}}}
    # DIAX7B: the control it would press names the request, or it is the bare play control of the card titled as the
    # request (only Select-BaxySpotifySearchResult's binding to that card chooses a bare «reproducir» in query mode).
    $namesRequest=$null -ne $choice.Play -and (($null -ne $choice.Card -and $choice.Play.Fold -in @('reproducir','play')) -or (Test-BaxySpotifyResultNamesRequest $Title (Get-BaxySpotifyPressedResult $choice.Play.Fold '')))
    $resultsShown=Test-BaxySpotifyResultsShown $Mode ($null -ne $resultsGroup) (Test-BaxySpotifyPageBeforeLeft $Rows $PageBefore) $choice.Keys $CandidateBefore $StableMs $namedBefore $namesRequest
    return [pscustomobject]@{Choice=$choice;Key=$choice.Keys;Ready=$resultsShown -and ($null -ne $choice.Play -or $null -ne $choice.Card)}
}
function Test-BaxySpotifyPageBeforeLeft($Rows,$PageBefore){
    # Whether the page shown before the search left: a play control of it (Get-BaxySpotifyRowKey) no longer shows. With
    # no page before set aside (the box already held the query: that page was this search's) nothing tells it left.
    if($PageBefore.Count -eq 0){return $false}
    $now=New-Object 'System.Collections.Generic.HashSet[string]'
    foreach($row in $Rows){[void]$now.Add((Get-BaxySpotifyRowKey $row))}
    foreach($key in $PageBefore){
        $fold=$key.Substring($key.IndexOf('|')+1)
        if(($fold.StartsWith('reproducir ') -or $fold.StartsWith('play ')) -and -not $now.Contains($key)){return $true}
    }
    return $false
}
function Test-BaxySpotifyResultNamesRequest([string]$Request,[string]$Result){
    # Whether a result (folded, after its play word) is named as the request, by form, word by word as
    # Test-BaxySpotifyPlayingRelatesTo compares («andamio» in «andamios»): every word of four letters or more of the
    # request is in the result (an artist asked by name, its card); or every such word of the result is in the request
    # and they are at least half of the request's (a song asked with its artist: the top result card names the song
    # alone, «Reproducir {0}» in the client's language files, its rows «Reproducir {0}, de {1}»). A request with no such
    # word, all its words are words of the result.
    $long=@(($Request -split ' ')|Where-Object {$_.Length -ge 4})
    if($long.Count -eq 0){return Test-BaxySpotifyPlayingRelatesTo $Request @($Result)}
    $named=@($long|Where-Object {Test-BaxySpotifyPlayingRelatesTo $_ @($Result)}).Count
    if($named -eq $long.Count){return $true}
    $own=@(($Result -split ' ')|Where-Object {$_.Length -ge 4})
    if($own.Count -eq 0 -or 2*$named -lt $long.Count){return $false}
    foreach($word in $own){if(-not (Test-BaxySpotifyPlayingRelatesTo $word @($Request))){return $false}}
    return $true
}
function Test-BaxySpotifyResultsShown([string]$Mode,[bool]$TitledPage,[bool]$PageBeforeLeft,[string]$Shown,[string]$ShownBefore,[double]$StableMs,[bool]$NamedBefore,[bool]$NamesRequest){
    # DIAX7 (F13, uso real 16-11, 01:03 and 01:10: 24,6 s and 23,0 s inside media.play.query; the client's own log drew
    # the results about 3 s after the search and took the press 17-18 s later): the client updated itself at 00:24 and
    # its search page no longer names its content «Spotify – Buscar» (search.page-title left its language files and its
    # search route), so every search waited for that name until its 20 s horizon and re-issued itself at 8 s. A titled
    # page still counts at its first look. Without one, the page is this search's when the page under the box was
    # replaced (a play control of the page before left: Test-BaxySpotifyPageBeforeLeft), the play controls it shows
    # (Select-BaxySpotifySearchResult: never of the page before) stood the same for a second (a page drawn in parts,
    # its songs before its top result, is not taken half drawn), and the one it would press is not named as a control
    # of the page before (that page drawn again under new runtime ids). The box holding the query tells nothing here:
    # it does 1.3 s after the search, 2-4 s before the results, while Home rows a client draws late are not of the
    # page before (fin2). Otherwise (a page before with no play control of its own, only the library's; the same
    # search again) the search waits the horizon as before. Held-out (20 simulated pages written blind, DIAX7): the same
    # control pressed as before in all 20, the mean wait from 11.2 s to 8.4 s.
    # DIAX7B (REVX2, D7-1): those three also hold with no result at all: Home drawn again under other ids while one of
    # its rows, or the library's sidebar, draws late («Reproducir Descubrimiento Semanal», «Reproducir Tus Me Gusta»
    # pressed at 2.4 s, the results due at 4.5 s). Nothing in the tree tells this search's page by form without its
    # title (no dump of the new client's search page in the repo; its other labels are words of each language), so the
    # page is also taken early only when the control it would press is named as the request
    # (Test-BaxySpotifyResultNamesRequest); a result named otherwise waits the horizon, as the 1.5.5 does.
    if($Mode -ne 'query' -or $TitledPage){return $true}
    return $PageBeforeLeft -and $Shown -ne '' -and $Shown -eq $ShownBefore -and $StableMs -ge 1000 -and -not $NamedBefore -and $NamesRequest
}
function Get-BaxySpotifyNotFoundDetail($Rows,$PageBefore,[int]$Shown,[int]$Searches,[bool]$ColdStart,[bool]$BoxHoldsQuery,[bool]$Iconic,[bool]$Front,[string]$CoveredBy){
    # SP3 (tandas n9/n10 del notebook, t1-c07 and t2-c01: played in n9, «spotify_exact_result_not_found» after 24 s in
    # n10 with no stage, detail or times): what the last look of the search page showed, private codes for the log.
    # uiaElementsRead: named elements; before: of them, the page before the search; plays: play controls («reproducir …»);
    # fresh: of them, not of the page before; shown: those Select-BaxySpotifySearchResult kept (on screen, in the
    # result band); box: the search box holds the query; iconic: the window is minimized.
    # TZ-SP (tandas z2 del notebook, t2-c01 and t4-c01: twice every element as before and the box never the query, the
    # call after found the results already drawn): front: the client's window is the one in front; covered: the
    # processes whose windows above it cover all of it (BaxySpotifyNative.CoveredBy), 0 when some part of it shows.
    $before=@(foreach($row in $Rows){if($PageBefore.Contains((Get-BaxySpotifyRowKey $row))){$row}})
    $plays=@(foreach($row in $Rows){if($row.Type -eq [Windows.Automation.ControlType]::Button -and ($row.Fold.StartsWith('reproducir ') -or $row.Fold.StartsWith('play '))){$row}})
    $fresh=@(foreach($row in $plays){if(-not $PageBefore.Contains((Get-BaxySpotifyRowKey $row))){$row}})
    return "spotify_exact_result_not_found;searches=$Searches;cold=$([int]$ColdStart);uiaElementsRead=$($Rows.Count);before=$($before.Count);plays=$($plays.Count);fresh=$($fresh.Count);shown=$Shown;box=$([int]$BoxHoldsQuery);iconic=$([int]$Iconic);front=$([int]$Front);covered=$(if($CoveredBy){$CoveredBy}else{0})"
}
function Get-BaxySpotifySnapshot([Windows.Automation.AutomationElement]$Root,[Windows.Automation.Condition]$Condition=$null){
    # Ronda 23 (t1-c07 «pon lo-fi para estudiar en spotify plis», 34 s inside the search): every phase walked the
    # whole tree with TrueCondition and then read Name, ControlType, BoundingRectangle and IsOffscreen of each element
    # across the process boundary, loop after loop. One FindAll now brings only the named elements (every control
    # this script looks at has a name) with those four properties cached in the same call; the loops read the copy,
    # each name folded once. A phase that looks for one kind of control passes its own condition (discovery: the
    # search combo, and the play buttons while a cold client builds its page).
    $cache=New-Object Windows.Automation.CacheRequest
    $cache.AutomationElementMode=[Windows.Automation.AutomationElementMode]::Full
    $cache.TreeScope=[Windows.Automation.TreeScope]::Element
    $cache.Add([Windows.Automation.AutomationElement]::NameProperty)
    $cache.Add([Windows.Automation.AutomationElement]::ControlTypeProperty)
    $cache.Add([Windows.Automation.AutomationElement]::BoundingRectangleProperty)
    $cache.Add([Windows.Automation.AutomationElement]::IsOffscreenProperty)
    $cache.Add([Windows.Automation.AutomationElement]::RuntimeIdProperty)
    $named=if($null -ne $Condition){$Condition}else{[Windows.Automation.NotCondition]::new([Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,''))}
    $activation=$cache.Activate()
    try {
        $found=$Root.FindAll([Windows.Automation.TreeScope]::Descendants,$named)
    } finally {
        $activation.Dispose()
    }
    $rows=New-Object 'System.Collections.Generic.List[object]'
    foreach($element in $found){
        try {
            $name=[string]$element.Cached.Name
            $id=(@($element.GetCachedPropertyValue([Windows.Automation.AutomationElement]::RuntimeIdProperty))-join '.')
            $rows.Add([pscustomobject]@{Element=$element;Id=$id;Name=$name;Fold=(Fold $name);Type=$element.Cached.ControlType;Rect=$element.Cached.BoundingRectangle;Offscreen=$element.Cached.IsOffscreen})
        } catch {}
    }
    return ,$rows
}
function Read-BaxySpotifySearchValue([Windows.Automation.AutomationElement]$searchElement){
    $controls=@($searchElement)
    try {
        $editCondition=[Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::ControlTypeProperty,
            [Windows.Automation.ControlType]::Edit)
        $edit=$searchElement.FindFirst(
            [Windows.Automation.TreeScope]::Descendants,
            $editCondition)
        if($null -ne $edit){$controls+=@($edit)}
    } catch {}
    foreach($control in $controls){
        try {
            $valuePattern=$null
            if($control.TryGetCurrentPattern(
                [Windows.Automation.ValuePattern]::Pattern,
                [ref]$valuePattern)){
                $value=Fold([string]([Windows.Automation.ValuePattern]$valuePattern).Current.Value)
                if($value){return $value}
            }
        } catch {}
    }
    return $null
}
try {
    # M169: a client with no window yet, or whose process started under a
    # minute ago, is launching now: its accessibility tree is still partial.
    $settledSince=(Get-Date).AddSeconds(-60)
    $coldStart=$null -eq (Get-Process Spotify -ErrorAction SilentlyContinue|Where-Object {$_.MainWindowHandle -ne 0 -and $(try{$_.StartTime -lt $settledSince}catch{$true})}|Select-Object -First 1)
    Start-Process 'spotify:'
    $process=$null
    $search=$null
    $playableSeen=$false
    # The former 500 ms blind startup pause plus 12 s discovery window are
    # retained as one 12.5 s terminal horizon. Observe immediately so a warm
    # client does not pay either pause.
    $searchDeadline=(Get-Date).AddMilliseconds(12500)
    # Discovery looks for the search combo (and, for a client still building its page, a play button): it asks UIA
    # for those control types only instead of every named element.
    $discoveryCombos=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::ComboBox)
    $discoveryCombosAndButtons=[Windows.Automation.OrCondition]::new($discoveryCombos,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Button))
    do {
        $process=Select-BaxySpotifyClientProcess (Get-Process Spotify -ErrorAction SilentlyContinue)
        if($null -ne $process){
            try {
                $root=[Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
                $all=Get-BaxySpotifySnapshot $root $(if($coldStart -and -not $playableSeen){$discoveryCombosAndButtons}else{$discoveryCombos})
                foreach($element in $all){try{$name=$element.Fold;$type=$element.Type;if($null -eq $search -and $type -eq [Windows.Automation.ControlType]::ComboBox -and ($name -like '*reproducir*' -or $name -like '*play*')){$search=$element.Element};if($type -eq [Windows.Automation.ControlType]::Button -and ($name.StartsWith('reproducir ') -or $name.StartsWith('play '))){$playableSeen=$true};if($null -ne $search -and (Test-BaxySpotifyContentExposed $coldStart $playableSeen)){break}}catch{}}
            } catch {}
        }
        if($null -ne $search -and (Test-BaxySpotifyContentExposed $coldStart $playableSeen)){break}
    } while((Wait-BaxyPoll $searchDeadline $pollMs))
    if($null -eq $process){throw 'spotify_window_missing'}
    if($null -eq $search){throw 'spotify_search_box_missing'}
    if(-not (Confirm-BaxySpotifyForeground $process.MainWindowHandle)){throw 'spotify_foreground_not_verified'}
    # Feria 02-12: discovery's end apart from the read of the page before (both were «started» until the search).
    Add-BaxySpotifyMark 'discovered'
    # Spotify's search combo displays a transient suggestion overlay.  UIA may
    # still expose controls from the page behind that overlay, so clicking one
    # is not a verified selection.  Navigate to the canonical desktop search
    # URI instead and only inspect controls from the resulting page: the page
    # shown before it (behind an overlay or not) is read once here, and none of
    # its elements is ever a result (Get-BaxySpotifyPageBefore).
    $foldTitle=Fold($title)
    $valueBefore=Read-BaxySpotifySearchValue $search
    $keysBefore=if($valueBefore -ne $foldTitle){@((Get-BaxySpotifySnapshot ([Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)))|ForEach-Object {Get-BaxySpotifyRowKey $_})}else{@()}
    $pageBefore=Get-BaxySpotifyPageBefore $valueBefore $foldTitle $keysBefore
    $searchUri='spotify:search:'+[Uri]::EscapeDataString($title)
    if((Get-Date) -ge $hardEnd){throw 'spotify_deadline_reached'}
    Start-Process $searchUri
    $searchedAt=Get-Date
    $searches=1
    Add-BaxySpotifyMark;$stage='searched'
    # The desktop client can take several seconds to replace the previous
    # page after resolving a spotify:search URI: the first observation that
    # shows a result of this search ends the wait, never a blind sleep.
    # MUSIC1753: a client launched seconds earlier renders its search page late;
    # the bounded wait is 12 s. M169: a page that shows nothing playable at all
    # is still being built (or its search did not land) and gets 20 s and one
    # re-issued search (the adapter budget of 65 s covers 12.5 + 20 + 12 + 15).
    $searchPageDeadline=$searchedAt.AddSeconds(12)
    $searchPageReady=$false
    $searchObservationError=$null
    $lookBefore=''
    $lookSince=Get-Date
    do {
        try {
            $lookAt=Get-Date
            $root=[Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
            $all=Get-BaxySpotifySnapshot $root
            $searchRect=$search.Current.BoundingRectangle
            $windowRect=$root.Current.BoundingRectangle
            $alreadyPausedControl=$false
            foreach($element in $all){try{if($element.Type -eq [Windows.Automation.ControlType]::Button -and $element.Fold -in @('pausar','pause')){$alreadyPausedControl=$true;break}}catch{}}
            $beforeNowPlaying=''
            foreach($element in $all){try{if($script:BaxySpotifyPlayingLabel.IsMatch($element.Name)){$beforeNowPlaying=Get-BaxySpotifyPlayingLine $element.Name;break}}catch{}}
            $look=Get-BaxySpotifySearchLook $all $pageBefore $Mode $foldTitle $searchRect $windowRect $lookBefore ($lookAt-$lookSince).TotalMilliseconds
            if($look.Key -ne $lookBefore){$lookBefore=$look.Key;$lookSince=$lookAt}
            $choice=$look.Choice
            $playCandidate=$choice.Play
            $candidate=$choice.Card
            $candidateIdentity=$choice.Identity
            $candidateAlreadyPlaying=$null -ne $candidate -and $candidateIdentity -and (Test-BaxySpotifyNowPlayingIs $beforeNowPlaying $foldTitle $candidateIdentity)
            if($Mode -eq 'exact' -and $candidateAlreadyPlaying -and $alreadyPausedControl){
                # BAXY Renew audit 2026-10-15 (S4): the title already plays and nothing is pressed: the receipt says
                # what was observed (the client's window title and its now-playing line), that it was already playing,
                # and no effect ($effect is still false), never the requested title as the one seen.
                [pscustomobject]@{ok=$true;effectObserved=$effect;alreadyPlaying=$true;error=$null;title=(Get-Process -Id $process.Id -ErrorAction Stop).MainWindowTitle;observedNowPlaying=$beforeNowPlaying;processId=$process.Id}|ConvertTo-Json -Compress;exit 0
            }
            # Get-BaxySpotifySearchLook tells whether this is the search's page; at the horizon the last observation is
            # taken as it is.
            $searchPageReady=$look.Ready
            $searchObservationError=$null
        } catch {
            $searchPageReady=$false
            $searchObservationError=$_
        }
        if($searchPageReady){Add-BaxySpotifyMark 'results';break}
        if($null -eq $searchObservationError){
            $searchPageDeadline=$searchedAt.AddSeconds(20)
            if(Test-BaxySpotifyResearch $searches (((Get-Date)-$searchedAt).TotalMilliseconds)){
                $searches=2
                Start-Process $searchUri
                Add-BaxySpotifyMark 'researched'
            }
        }
    } while((Wait-BaxyPoll $searchPageDeadline $pollMs))
    if(-not $searchPageReady -and $null -ne $searchObservationError){throw $searchObservationError}
    if($null -eq $playCandidate){
        if($null -eq $candidate){
            # SP3: like every other failure, where it stopped (stage), what the last look showed (detail) and when.
            Add-BaxySpotifyMark
            $detail=Get-BaxySpotifyNotFoundDetail $(if($null -ne $all){$all}else{@()}) $pageBefore $(if($null -ne $choice){$choice.Shown}else{0}) $searches $coldStart ((Read-BaxySpotifySearchValue $search) -eq $foldTitle) ([BaxySpotifyNative]::IsIconic($process.MainWindowHandle)) ([BaxySpotifyNative]::GetForegroundWindow() -eq $process.MainWindowHandle) ([BaxySpotifyNative]::CoveredBy($process.MainWindowHandle))
            [pscustomobject]@{ok=$false;effectObserved=$effect;error='spotify_exact_result_not_found';stage=$stage;detail=$detail;timings=$timings}|ConvertTo-Json -Compress;exit 2
        }
        if($null -eq $playCandidate){
            Add-BaxySpotifyMark;$stage='candidate'
            if(-not (Confirm-BaxySpotifyForeground $process.MainWindowHandle)){throw 'spotify_foreground_not_verified'}
            InvokeElement $candidate.Element
            Add-BaxySpotifyMark;$stage='result'
            $detailDeadline=(Get-Date).AddSeconds(12)
            $detailObservationError=$null
            do {
                try {
                    $root=[Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
                    $all=Get-BaxySpotifySnapshot $root
                    foreach($element in $all){try{
                        $rect=$element.Rect
                        $name=$element.Fold
                        $matches=if($Mode -eq 'query'){
                            $name -in @('reproducir','play') -or $name.StartsWith('reproducir ') -or $name.StartsWith('play ')
                        }else{
                            Test-BaxySpotifyPlaysTitle $name $foldTitle
                        }
                        if($element.Type -eq [Windows.Automation.ControlType]::Button -and -not $element.Offscreen -and $rect.Width -gt 0 -and $rect.Height -gt 0 -and $matches -and $rect.Top -gt ($searchRect.Top+20) -and $rect.Left -ge $windowRect.Left -and $rect.Right -le $windowRect.Right){
                            $playCandidate=$element
                            break
                        }
                    }catch{}}
                    $detailObservationError=$null
                } catch {
                    $detailObservationError=$_
                }
                if($null -ne $playCandidate){break}
            } while((Wait-BaxyPoll $detailDeadline $pollMs))
            if($null -eq $playCandidate -and $null -ne $detailObservationError){throw $detailObservationError}
        }
    }
    $pauseAlready=$false
    if($null -eq $playCandidate){foreach($element in $all){try{$rect=$element.Rect;$name=$element.Fold;if($element.Type -eq [Windows.Automation.ControlType]::Button -and -not $element.Offscreen -and $rect.Width -gt 0 -and $rect.Height -gt 0 -and (Test-BaxySpotifyPlaysTitle $name $foldTitle)){$playCandidate=$element;break}}catch{}}}
    foreach($element in $all){try{$name=$element.Fold;if($element.Type -eq [Windows.Automation.ControlType]::Button -and $name -in @('pausar','pause')){$pauseAlready=$true;break}}catch{}}
    if($null -eq $playCandidate){
        [pscustomobject]@{ok=$false;effectObserved=$effect;error='spotify_exact_play_control_not_found'}|ConvertTo-Json -Compress;exit 2
    }
    $selectedControlName=[string]$playCandidate.Name
    $selectedFold=Fold($selectedControlName)
    $selectedRect=$playCandidate.Rect
    $selectedPauseName=Get-BaxySpotifyPauseName $selectedFold
    $pressedResult=Get-BaxySpotifyPressedResult $selectedFold $(if($null -ne $candidate){(@($foldTitle,$candidateIdentity)|Where-Object {$_})-join ' '}else{''})
    # A same-named context that was already playing is not this press's doing.
    $flipBefore=$false
    foreach($element in $all){try{if($element.Type -eq [Windows.Automation.ControlType]::Button -and $selectedPauseName -and $element.Fold -eq $selectedPauseName -and ($selectedPauseName -notin @('pausar','pause') -or (Test-BaxySpotifyNear $element.Rect $selectedRect))){$flipBefore=$true;break}}catch{}}
    if(-not (Confirm-BaxySpotifyForeground $process.MainWindowHandle)){throw 'spotify_foreground_not_verified'}
    if((Get-Date) -ge $hardEnd){throw 'spotify_deadline_reached'}
    $effect=$true
    InvokeElement $playCandidate.Element
    $presses=1
    $repressedAt=$null
    $pressIgnored=$false
    $pressedAt=Get-Date
    Add-BaxySpotifyMark;$stage='play_clicked'
    $deadline=(Get-Date).AddSeconds(15)
    $verified=$false
    $resumedOnly=$false
    $playObservationError=$null
    do {
        try {
            $root=[Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
            $all=Get-BaxySpotifySnapshot $root
            $nowPlaying=$false
            $pause=$false
            $selectedFlipped=$false
            $replayControl=$null
            foreach($element in $all){try{$name=$element.Fold;if($script:BaxySpotifyPlayingLabel.IsMatch($element.Name)){$playingIdentity=Get-BaxySpotifyPlayingLine $element.Name;if(Test-BaxySpotifyNowPlayingIs $playingIdentity $foldTitle $candidateIdentity){$nowPlaying=$true}};if($element.Type -eq [Windows.Automation.ControlType]::Button -and $name -in @('pausar','pause')){$pause=$true}}catch{}}
            foreach($element in $all){try{
                if($element.Type -eq [Windows.Automation.ControlType]::Button){
                    $name=$element.Fold
                    $rect=$element.Rect
                    # A bare «pausar» is also the player bar's own control: only
                    # the one standing where the pressed control stood counts.
                    if(-not $flipBefore -and $selectedPauseName -and $name -eq $selectedPauseName -and ($name -notin @('pausar','pause') -or (Test-BaxySpotifyNear $rect $selectedRect))){$selectedFlipped=$true}
                    if($name -eq $selectedFold -and -not $element.Offscreen -and $rect.Width -gt 0 -and $rect.Height -gt 0 -and (Test-BaxySpotifyNear $rect $selectedRect)){$replayControl=$element}
                }
            }catch{}}
            $observedNowPlaying=''
            foreach($element in $all){try{if($script:BaxySpotifyPlayingLabel.IsMatch($element.Name)){$observedNowPlaying=Get-BaxySpotifyPlayingLine $element.Name;break}}catch{}}
            if($Mode -eq 'query'){
                $windowNow=Fold((Get-Process -Id $process.Id -ErrorAction Stop).MainWindowTitle)
                $evidence=Get-BaxySpotifyQueryEvidence $pause $observedNowPlaying $beforeNowPlaying $pauseAlready $selectedFlipped $pressedResult @($observedNowPlaying,$windowNow)
                $verified=$evidence -notin @('none','resumed')
                # Only the loaded track resumed: the wait goes on to its end (the line or the control may still move
                # to the result), and only a wait that never saw more ends unconfirmed.
                if($evidence -eq 'resumed'){$resumedOnly=$true}
            }else{
                $verified=Test-BaxySpotifyPlaybackVerified $Mode $pause $nowPlaying $observedNowPlaying $beforeNowPlaying $pauseAlready $selectedFlipped
            }
            $playObservationError=$null
            if(-not $verified -and (Test-BaxySpotifyRepress $presses (((Get-Date)-$pressedAt).TotalMilliseconds) $pause $pauseAlready $observedNowPlaying $beforeNowPlaying $selectedFlipped ($null -ne $replayControl))){
                # The first press landed before the client took it (a client
                # restored seconds earlier). Counted before pressing: never twice.
                $presses=2
                $repressedAt=Get-Date
                if(Confirm-BaxySpotifyForeground $process.MainWindowHandle){InvokeElement $replayControl.Element}
            }
            elseif(-not $verified -and $null -ne $repressedAt -and (Test-BaxySpotifyPressIgnored $presses (((Get-Date)-$repressedAt).TotalMilliseconds) $pause $pauseAlready $observedNowPlaying $beforeNowPlaying $selectedFlipped)){
                $pressIgnored=$true
            }
        } catch {
            $verified=$false
            $playObservationError=$_
        }
        if($verified -or $pressIgnored){break}
    } while((Wait-BaxyPoll $deadline $pollMs))
    if(-not $verified -and $null -ne $playObservationError){throw $playObservationError}
    $failure=if($verified){$null}elseif($resumedOnly){'spotify_query_result_not_confirmed'}else{'spotify_'+$stage+'_not_verified'}
    $observedTitle=(Get-Process -Id $process.Id -ErrorAction Stop).MainWindowTitle
    # DIAX3 (F13, uso real 16-11: 24,6 s y 23,0 s dentro de media.play.query sin saber en qué etapa): the stage times
    # also on success, for a measurement that runs the script, as stageTimings: the adapter copies only ObservedFields
    # to a receipt, and a failure the adapter makes of a success (WithDiagnostic) copies «timings», not this.
    Add-BaxySpotifyMark 'verified'
    [pscustomobject]@{ok=$verified;effectObserved=$effect;error=$failure;title=$observedTitle;selectedControl=$selectedControlName;pressedResult=$pressedResult;beforeNowPlaying=$beforeNowPlaying;observedNowPlaying=$observedNowPlaying;playbackEvidence=$(if($Mode -eq 'query' -and $verified){$evidence}else{$null});processId=$process.Id;stageTimings=$timings}|ConvertTo-Json -Compress
} catch {
    Add-BaxySpotifyMark
    $cause=$_.Exception.Message
    # Ronda B: past the press the failure also says what it pressed, what the client showed playing before it and
    # at its last read after it, and the window title read now; before the press none of them is told.
    $pressedTitle=$null
    if($effect){try{$pressedTitle=(Get-Process -Id $process.Id -ErrorAction Stop).MainWindowTitle}catch{}}
    [pscustomobject]@{ok=$false;effectObserved=$effect;error='spotify_uia_failed';stage=$stage;detail=$cause;timings=$timings;selectedControl=$(if($effect){$selectedControlName}else{$null});beforeNowPlaying=$(if($effect){$beforeNowPlaying}else{$null});observedNowPlaying=$(if($effect){$observedNowPlaying}else{$null});title=$pressedTitle}|ConvertTo-Json -Compress
    exit 2
}

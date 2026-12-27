using System.Text.Json;
using static RadioMixer.UI.Kit;

namespace RadioMixer;

public partial class MainWindow
{
    // One result in memory, scoped to the current profile. The application never
    // stores provider messages, addresses or credentials in its diagnostics.
    private sealed record AudioNote(long Id,TidalAudioIssue Issue,bool Game);
    private AudioNote? _audioNote;
    private int _audioRevision;
    private TextBlock? _audioSummary;
    private string AudioSummary => _audioNote?.Issue.Title??
        (_api.LibraryOnly?Loc.T("ThisProfileHasAuthorizedLibraryAccess"):
         _player.Open?Loc.T("FullPlaybackEnabledOnThisPc"):
         Loc.T("TidalChecksOnPlay"));

    private void ClearAudioNote()
    {
        ++_audioRevision;
        _audioNote=null;
        if(_audioSummary!=null)_audioSummary.Text=AudioSummary;
        if(AudioDetails.Visibility!=Visibility.Visible)return;
        _toasts.Stop();
        Toast.Visibility=MiniNotice.Visibility=AudioDetails.Visibility=Visibility.Collapsed;
        Toast.IsHitTestVisible=false;
    }

    private void ReportAudioIssue(long id,TidalAudioIssue issue,bool game)
    {
        if(_shutting || !_api.Personal || !_api.UsesV2 || !_api.SignedIn || id<=0)return;
        _audioNote=new(id,issue,game);
        if(_audioSummary!=null)_audioSummary.Text=AudioSummary;
        Notify(issue.Title);
        if(!Overlay.IsVisible)
        {
            AudioDetails.Visibility=Visibility.Visible;
            Toast.IsHitTestVisible=true;
        }
    }

    private async Task ReportGameAudioIssue(long id)
    {
        if(_link.Current?.StationId==LocalStationId){Notify(Loc.T("LocalReadFailed"));return;}
        string generic=Loc.T("GamePlaybackFailed");
        var api=_api;
        var user=api.User;
        int revision=++_audioRevision;
        if(!api.Personal || !api.UsesV2 || !api.SignedIn){Notify(generic);return;}
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(Life);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        TidalAudioIssue? issue=null;
        try{issue=await api.GameAudioIssue(id,limit.Token);}
        catch(Exception ex) when(ex is HttpRequestException or HumanError or OperationCanceledException or JsonException or ObjectDisposedException){}
        if(_shutting || _api!=api || !ReferenceEquals(user,api.User) || revision!=_audioRevision ||
           _link.Current?.FailedId!=id || _lastFail!=id)return;
        if(issue!=null)ReportAudioIssue(id,issue,true);
        else Notify(generic);
    }

    private void AudioDetailsClick(object sender,RoutedEventArgs e)=>ShowTidalAudioDetails();

    private void ShowTidalAudioDetails()
    {
        if(_shutting || !_api.Personal || !_api.UsesV2 || !_api.SignedIn || Overlay.IsVisible)return;
        var note=_audioNote;
        var issue=note?.Issue;
        var panel=V();
        var actions=H();
        int revision=_profileRevision;
        actions.HorizontalAlignment=HorizontalAlignment.Right;
        if(issue!=null && note!=null)
        {
            Text(note.Game?Loc.T("GameRadioStatus"):Loc.T("OnThisPc"),11.5,"Signal",700).Put(panel);
            Paragraph(issue.Title,16,"Text",650).Spaced(0,7).Put(panel);
            Paragraph(issue.Explanation,13.5).Spaced(0,7).Put(panel);
            var code=GridOf("* auto");
            var value=Text(issue.Code,12.5,"Text",560);
            value.FontFamily=new System.Windows.Media.FontFamily("Consolas");
            value.ToolTip=issue.Code;
            value.Put(code);
            var copy=IconButton("copy",Loc.T("CopyCode"),null,16,30);
            copy.Click+=(_,_)=>{
                if(revision!=_profileRevision)return;
                try
                {
                    Clipboard.SetText(issue.Code);
                    copy.Content=Icon("check",16,"Text");
                    copy.ToolTip=Loc.T("CodeCopied");
                }
                catch(System.Runtime.InteropServices.ExternalException){copy.ToolTip=Loc.T("ClipboardBusyTryAgain");}
            };
            copy.Put(code,1);
            Card(code,7,"Input",10).Spaced(0,16).Put(panel);
            if(issue.Temporary && !note.Game && DesktopPlayback && _current?.Id==note.Id)
                ActionButton(Loc.T("Retry"),()=>{
                    EndDialog();
                    if(revision==_profileRevision && ReferenceEquals(note,_audioNote) && DesktopPlayback &&
                       _current is {} current && current.Id==note.Id)StartDesktop(current);
                },"refresh-cw").Spaced(0,0,9).Put(actions);
        }
        else
        {
            Paragraph(NeedsPlaybackConsent?Loc.T("PlaybackPermissionIsMissing"):
                _player.Open?Loc.T("PlayingTheFullTrack"):Loc.T("TidalProfileConnected"),16,"Text",650).Put(panel);
            Paragraph(NeedsPlaybackConsent?
                Loc.T("ConfirmPlaybackInBrowser"):
                Loc.T("TidalPlaybackDescription"),
                13.5).Spaced(0,8).Put(panel);
            if(NeedsPlaybackConsent)ActionButton(Loc.T("Authorize"),()=>{EndDialog();RequestTidalAccess();},"arrow-up-right").Spaced(0,0,9).Put(actions);
        }
        ActionButton(Loc.T("Close"),EndDialog,null,"Text").Put(actions);
        actions.Spaced(0,22).Put(panel);
        Modal(Loc.T("TidalPlayback"),panel,485);
    }
}

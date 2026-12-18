using System.Windows.Automation;
using System.Net.Http;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private bool SupportsLibraryImport => !Store.PrivateProfile && !Store.IsPersonal && !_api.Personal;
    private int? _loadingLibraryFor, _failedLibraryFor;
    private bool WaitingForLibrary=>_restoringProfile || _loadingLibraryFor==_profileRevision;
    private bool LibraryReadFailed=>_failedLibraryFor==_profileRevision && _api.SignedIn;

    // A linked provider owns the empty / loading state of its own library.
    private bool CanStartLibrary => SupportsLibraryImport && !Store.InvalidConfig &&
        !TidalLinked && !SpotifyLinked && !WaitingForLibrary && !LibraryReadFailed && !_signingIn &&
        !_tidalConnecting && !_spotifyConnecting && !_tidalLoading && !_spotifyLoading;

    // Unknown and genuinely empty are different states. A failed startup
    // request must not tell existing listeners to link their account again.
    private async Task<bool> TryLoadLibrary(int revision)
    {
        if(_shutting || revision!=_profileRevision || !_api.SignedIn || _loadingLibraryFor==revision)return false;
        bool initial=SupportsLibraryImport && _library.Count==0;
        if(initial)
        {
            _loadingLibraryFor=revision;
            _failedLibraryFor=null;
            RefreshSidebar();
            if(_page==Page.Library && !TidalLinked && !SpotifyLinked)LibraryPage();
        }
        try
        {
            await RefreshLibrary(revision);
            return true;
        }
        catch(Exception ex) when(ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or HumanError)
        {
            if(!_shutting && revision==_profileRevision && _api.SignedIn)
            {
                if(initial && _loadingLibraryFor==revision)
                {
                    _loadingLibraryFor=null;
                    _failedLibraryFor=revision;
                    RefreshSidebar();
                    if(_page==Page.Library)LibraryPage();
                    else if(_page==Page.Stations)StationsPage();
                }
                Notify(Loc.T("PlaylistRefreshFailed"));
            }
            return false;
        }
    }

    private StackPanel LibraryStart(bool radio=false)
    {
        var panel=V();
        panel.MaxWidth=590;
        panel.VerticalAlignment=VerticalAlignment.Center;
        AutomationProperties.SetAutomationId(panel,"LibraryStart");
        var title=Paragraph(Loc.T(radio && GameIntegrationEnabled?"UsePlaylistsOnTheRadio":"LibraryStartTitle"),19,"Text",700).Put(panel);
        title.TextAlignment=TextAlignment.Center;

        // Use the same account chooser and import flow as the rest of the app.
        // Both library providers and the import flow require Google first.
        var actions=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Center};
        void Add(string key,Action action,string symbol,string tone)
        {
            var button=ActionButton(Loc.T(key),action,symbol,tone,42).Spaced(5,5,5,5).Put(actions);
            AutomationProperties.SetAutomationId(button,key);
            button.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
            actions.ItemWidth=Math.Max(double.IsNaN(actions.ItemWidth)?0:actions.ItemWidth,
                Math.Ceiling(button.DesiredSize.Width));
        }
        Add("LibraryStartConnect",Account,"link-2","Text");
        Add("LibraryStartImport",ImportDialog,"import","Input");
        actions.Spaced(0,12).Put(panel);
        if(!_api.SignedIn)
            Paragraph(Loc.T("LibraryStartGoogle"),12.5).Spaced(6,9,6).Put(panel).TextAlignment=TextAlignment.Center;
        return panel;
    }
}

using System.Windows.Automation;
using System.Windows.Markup;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private FrameworkElement LanguagePicker(bool compact=false)
    {
        var current=Loc.Languages.Single(l=>l.Code==Loc.Code);
        var system=Loc.Languages.Single(l=>l.Code==Loc.Resolve(null,Loc.SystemLanguage));
        var automatic=!Loc.Languages.Any(l=>l.Code==Store.Prefs.UiLanguage);
        var caption=automatic?Loc.F("SystemLanguageName",system.Name):current.Name;
        var line=compact
            ? H(Icon("globe",14,"Muted").Spaced(0,0,6),Text(current.Name,12,"Muted",550),Icon("chevron-down",12,"Muted").Spaced(5))
            : H(Icon("languages",17,"Text").Spaced(0,0,9),Text(caption,13,"Text",600),Icon("chevron-down",15,"Muted").Spaced(12));
        var button=ButtonOf(line,tip:compact?Loc.T("LauncherLanguage")+" · "+caption:Loc.T("LanguageNote"));
        button.Height=compact?30:38;
        button.Padding=compact?new Thickness(7,0,5,0):new Thickness(13,0,12,0);
        if(!compact)button.Background=BrushFor("Input");
        AutomationProperties.SetAutomationId(button,"LanguagePicker");
        AutomationProperties.SetHelpText(button,Loc.T("InterfaceLanguage")+" · "+Loc.T("LanguageNote"));
        AutomationProperties.SetName(button,Loc.T("LauncherLanguage")+"  ·  "+caption);
        // Fit all languages on a typical display. The menu scrolls on shorter screens.
        button.Click+=(_,_)=>Menu(new MenuAnchor(button,false,Math.Min(560,SystemParameters.WorkArea.Height*.8)),LanguageOptions());
        if(compact)return button;
        return H(Text(Loc.T("Language"),13,"Muted",550).Spaced(0,0,12),button);
    }

    private (string Icon,string Name,Action Choose)[] LanguageOptions()
    {
        var system=Loc.Languages.Single(l=>l.Code==Loc.Resolve(null,Loc.SystemLanguage));
        var options=new List<(string,string,Action)>();
        bool automatic=!Loc.Languages.Any(l=>l.Code==Store.Prefs.UiLanguage);
        options.Add((automatic?"check":"monitor",Loc.T("SystemLanguage")+"  ·  "+system.Name,()=>SelectLanguage("")));
        foreach(var language in Loc.Languages)
        {
            string code=language.Code;
            options.Add((Store.Prefs.UiLanguage==code?"check":"globe",language.Name,()=>SelectLanguage(code)));
        }
        return options.ToArray();
    }

    private void SelectLanguage(string code)
    {
        if(code==Store.Prefs.UiLanguage || (code.Length>0 && !Loc.Languages.Any(l=>l.Code==code)))return;
        string previous=Store.Prefs.UiLanguage;
        Store.Prefs.UiLanguage=code;
        try{Store.SavePreferences();}
        catch(Exception ex){Store.Prefs.UiLanguage=previous;Notify(Friendly.Error(ex));return;}

        Loc.Apply(code);
        ApplyWindowLanguage();
        if(_choosingUsageMode)
        {
            LocalizeWindowTitle();
            RefreshTaskbarTransport();
            ShowUsageChoice();
            return;
        }
        // Refresh persistent controls in place. Don't recreate the window or
        // reconnect the player, and keep search categories and station IDs intact.
        Nav.Children.Clear();
        _tabs.Clear();
        SetupNavigation();
        LocalizeWindowTitle();
        SetHomeLinks();
        UpdatePanelButtons();
        _settings.Tip(Loc.T("Settings"));
        RefreshNavigation();
        Welcome.Content=null;
        _shelfKey=null;
        DisplayAccount();
        RefreshTransportLabels();
        RefreshOutputButton();
        ShowStations();
        ShowShelf();
        NowPlaying(true);
        if(_page==Page.Settings)SettingsPage();
        Notify(Loc.T("LanguageChanged"));
    }

    private void ApplyWindowLanguage()
    {
        Language=XmlLanguage.GetLanguage(Loc.Code);
        // Mirror reading order inside each pane. Keep the title bar, playback
        // timeline, volume, mini-player controls and keyboard directions fixed.
        var direction=Loc.Direction;
        Body.FlowDirection=Sidebar.FlowDirection=NowPanel.FlowDirection=direction;
        SearchBorder.FlowDirection=Dialog.FlowDirection=Toast.FlowDirection=direction;
        AccountBtn.FlowDirection=GameStatus.FlowDirection=MiniStatus.FlowDirection=direction;
    }

    private void LocalizeWindowTitle()
    {
        if(Store.PrivateProfile)Title=DesktopProfile.DeviceLogin?Loc.T("RadioMixerLinkDevice"):Loc.T("RadioMixerPersonal");
    }

    private void SetupNavigation()
    {
        _localNavTitle=null;
        LocalNavigation.Children.Clear();
        LocalNavigation.Visibility=LocalOnly?Visibility.Visible:Visibility.Collapsed;
        // The local destinations are always one click away in the header.
        HistoryButtons.Visibility=QueueButton.Visibility=LocalOnly?Visibility.Collapsed:Visibility.Visible;
        BrandButton.Tip(Loc.T(LocalOnly?"LocalFiles":"Home"));
        if(!Store.PrivateProfile)SearchBorder.Visibility=AccountBtn.Visibility=LocalOnly?Visibility.Collapsed:Visibility.Visible;
        if(LocalOnly)
        {
            LocalNavigation.FlowDirection=Loc.Direction;
            foreach(var (page,label,icon) in new[]{(Page.LocalFiles,"LocalFiles","file-music"),(Page.Stations,"Radio","radio"),(Page.Queue,"Queue","list-music")})
            {
                var title=Text(Loc.T(label),13,"Text",650);
                if(page==Page.LocalFiles)_localNavTitle=title;
                var line=H(Icon(icon,17).Spaced(0,0,9),title);
                var button=ButtonOf(line,()=>Navigate(page),style:"Round").Spaced(0,0,4).Put(LocalNavigation);
                button.Height=34;
                button.Tag=page;
                button.Padding=new Thickness(13,0,13,0);
                AutomationProperties.SetName(button,title.Text);
                AutomationProperties.SetAutomationId(button,"LocalNav"+label);
            }
            LocalNavProgress(_localScan);
            return;
        }
        AddNav(Loc.T("Home"),Page.Home);
        AddNav(Loc.T("Library"),Page.Library);
        AddNav(Loc.T("LocalFiles"),Page.LocalFiles);
        if(GameIntegrationEnabled)AddNav(Loc.T("Radio"),Page.Stations);
        AddNav(Loc.T("History"),Page.History);
    }

    private void SearchWidthChanged(object sender,SizeChangedEventArgs e)
    {
        if(Placeholder!=null)UpdateSearchHint();
    }

    private void UpdateSearchHint()
    {
        var width=SearchBorder.ActualWidth;
        SearchHint.Visibility=width>=272 && SearchBox.Text.Length==0?Visibility.Visible:Visibility.Collapsed;
        Placeholder.Text=width<286 ? Loc.T("Search")+"…" : width<380 ? Loc.T("SearchTracksArtists") : Loc.T("SearchHint");
        SearchBorder.ToolTip=Loc.T("SearchHint");
    }

    private void RefreshTransportLabels()
    {
        _previousButton.Tip(Loc.T("PreviousShortcut"));
        _nextButton.Tip(Loc.T("NextShortcut"));
        _miniPrevious.Tip(Loc.T("Previous"));
        _miniNext.Tip(Loc.T("Next"));
        RefreshMiniPin();
        UpdateOrder();
        UpdateSound();
    }
}

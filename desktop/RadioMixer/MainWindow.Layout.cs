using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private bool _railCollapsed;
    private (bool Rail, bool Panel, string Language)? _panelButtonStyle;

    private void BackButtonClick(object sender,RoutedEventArgs e)=>BrowseButton(false);
    private void ForwardButtonClick(object sender,RoutedEventArgs e)=>BrowseButton(true);
    private void RefreshHistoryButtons()
    {
        bool valid=_historyOwner==(_profileRevision,_tidalRevision,_spotifyRevision);
        BackButton.IsEnabled=valid && _backPages.Any(CanRevisit);
        ForwardButton.IsEnabled=valid && _forwardPages.Any(CanRevisit);
    }

    // At small widths only one of the side panes can be fully expanded.
    // A resize never overwrites the user's preferred library width.
    private const int BothPanesWidth=1140;
    private void ToggleSidebar(object sender,RoutedEventArgs e)
    {
        Store.Prefs.CollapsedLibrary=!_railCollapsed;
        if(_railCollapsed && Surface.ActualWidth<BothPanesWidth)Store.Prefs.ShowNowPlaying=false;
        SetZoom();
        SaveSoon();
    }
    private void ToggleNowPanel(object sender,RoutedEventArgs e)
    {
        Store.Prefs.ShowNowPlaying=NowPanel.Visibility!=Visibility.Visible;
        SetZoom();
        SaveSoon();
    }
    private void UpdatePanelButtons()
    {
        bool panel=NowPanel.Visibility==Visibility.Visible;
        var state=(_railCollapsed,panel,Loc.Code);
        if(_panelButtonStyle==state)return;
        _panelButtonStyle=state;
        RailToggle.Content=Icon(_railCollapsed?"panel-left-open":"panel-left-close",17,"Muted");
        RailToggle.Tip(Loc.T(_railCollapsed?"ExpandLibrary":"CollapseLibrary"));
        NowToggle.Content=Icon(panel?"panel-right-close":"panel-right-open",18,panel?"Text":"Muted");
        NowToggle.Background=panel?BrushFor("Input"):Brushes.Transparent;
        NowToggle.Tip(Loc.T(panel?"HideNowPlaying":"ShowNowPlaying"));
    }

    private bool ArrangeWorkspace(double width,bool wide)
    {
        var locked=Store.PrivateProfile && !_api.SignedIn;
        bool canShowPanel=!locked && (!LocalOnly || _current?.IsLocal==true);
        bool showPanel=canShowPanel && (Store.Prefs.ShowNowPlaying??
            (wide && _page==Page.Playlist && _current!=null));
        bool compact=!LocalOnly && ((Store.Prefs.CollapsedLibrary??width<1040) || showPanel && width<BothPanesWidth);
        bool railChanged=_railCollapsed!=compact;
        _railCollapsed=compact;
        // All three rows share the same outer edges regardless of the open
        // page or panels. In DIPs the inset grows from 22 at 1920 to 38 at 2560.
        const double frameLimit=2640;
        double edge=Math.Round(Math.Max(0,width-1040)/40);
        double inset=Math.Max(edge,(width-frameLimit)/2);
        WorkspaceGrid.MaxWidth=Body.MaxWidth=frameLimit;
        WorkspaceGrid.Margin=new Thickness(edge,0,edge,0);
        // The middle column fills the frame. Scale its spacing from the
        // default 1240-wide window so the gaps beside the panes stay bounded.
        double gutter=Math.Round(Math.Clamp(26+(width-1240)*.04,16,56));
        double rail=locked || LocalOnly?0:compact?72:Math.Round(Math.Clamp(230+(width-1720)/20,230,272));
        double inspector=showPanel?Math.Round(Math.Clamp(width/6,width<980?232:260,352)):0;
        SidebarColumn.Width=new GridLength(rail);
        Sidebar.Visibility=RailToggle.Visibility=locked || LocalOnly?Visibility.Collapsed:Visibility.Visible;
        NowToggle.Visibility=canShowPanel?Visibility.Visible:Visibility.Collapsed;
        InspectorColumn.Width=new GridLength(inspector);
        bool changed=showPanel!=(NowPanel.Visibility==Visibility.Visible);
        NowPanel.Visibility=showPanel?Visibility.Visible:Visibility.Collapsed;
        if(changed && _page==Page.Home)FitHeading();
        Body.Margin=new Thickness(gutter,width<1040?12:width<1390?17:23,gutter,12);
        Wordmark.Visibility=compact && !locked?Visibility.Collapsed:Visibility.Visible;
        BrandColumn.Width=new GridLength(LocalOnly?gutter+98:locked?200:compact?88:rail);
        BrandButton.Margin=new Thickness(LocalOnly?gutter:compact?10:16,0,0,0);
        // Keep the content and toolbar together even on 32:9. The caption
        // buttons remain at the true right edge for the entire monitor.
        HeaderContent.Margin=new Thickness(inset,0,9,0);
        double captionGap=Math.Max(0,inset-130);
        WindowTools.Margin=new Thickness(captionGap,0,0,0);
        // The localized sign-in command must fit even when the sidebar is collapsed.
        // Signed-in names can still use ellipsis in compact windows.
        var account=Math.Clamp(145+(width-1140)*.20,_api.SignedIn?100:128,228);
        AccountBtn.MaxWidth=account;
        FitAccountNames();
        var reserved=BrandColumn.Width.Value+78+Math.Max(AccountBtn.MinWidth,account)+9+36+79+127+9+54;
        var search=Math.Min(Math.Clamp(width*.255,233,324),Math.Max(142,width-inset-captionGap-reserved));
        SearchColumn.Width=new GridLength(locked || LocalOnly?0:Math.Floor(search));
        var playerGutter=width<1040?16:22;
        PlayerContent.MaxWidth=frameLimit-2*playerGutter;
        PlayerContent.Margin=new Thickness(edge+playerGutter,0,edge+playerGutter,0);
        var minimum=Math.Clamp((width-298)/2,286,345);
        // Leave the queue, output selector, mute and a usable slider visible
        // while the optional game link is waiting for a connection.
        _playerSideWidth=Math.Max(minimum,(width-2*(edge+playerGutter))/3.4);
        FitOutputStatus();
        // Cover and margins take 78 DIP. In local mode only the queue
        // action is present, and even that disappears when nothing is playing.
        double reserve=LocalOnly?(_current?.IsLocal==true?110:78):146;
        FooterMetadata.MaxWidth=width>=1320?222:Math.Clamp(minimum-reserve,150,222);
        PlayerContent.ColumnDefinitions[0].MinWidth=PlayerContent.ColumnDefinitions[2].MinWidth=minimum;
        UpdatePanelButtons();
        if(railChanged)RefreshSidebar();
        return changed;
    }

    private void RefreshPlaybackPanels()
    {
        if(_mini || !_ready || _shutting)return;
        if(NowPanel.Visibility==Visibility.Visible)RefreshNowPanel();
        if(_page==Page.Home && HomeView.Visibility==Visibility.Visible)RefreshHomeMix();
    }
}

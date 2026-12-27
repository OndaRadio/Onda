using Microsoft.Win32;
using System.Diagnostics;
using System.Windows.Automation;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private readonly LocalMusicLibrary _localMusic;
    private List<Track> _localTracks=[];
    private IReadOnlyList<string> _localFolders=[];
    private TrackOrder _localOrder;
    private int _localWork;
    private bool _localLoaded;
    private TextBlock? _localStatus;
    private const string LocalStationId=Workspace.LocalStationId;
    private Dictionary<long,Track> _localStationSongs=[];
    private Mix? _localStationMix;
    private Task? _localRead;
    private LocalScan? _localScan;
    private Action? _refreshLocalStatus;
    private string? _localSummary;
    private bool _localWarning;
    private bool _leavingLocalImport;
    private LocalScan? _closingLocalScan;
    private long _lastLocalScan;
    private sealed class LocalScan(bool automatic,CancellationTokenSource cancel)
    {
        internal readonly bool Automatic=automatic;
        internal readonly CancellationTokenSource Cancel=cancel;
        internal LocalScanProgress? Progress;
        internal List<Track>? Preview;
        internal bool Visible=!automatic;
    }

    private bool LocalImportBusy=>_localScan is {Automatic:false};
    private List<Track> LocalDisplay=>_localScan?.Preview??_localTracks;

    private bool CheckLocalImportBeforeClose()
    {
        if(_leavingLocalImport || _localScan is not {Automatic:false,Visible:true} scan)return true;
        if(_closingLocalScan==scan)return false;
        var actions=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Right};
        ActionButton(Loc.T("LocalKeepImporting"),EndDialog,null,"Text").Spaced(0,4,8,0).Put(actions);
        ActionButton(Loc.T("LocalExit"),()=>
        {
            EndDialog();
            if(_localScan==scan)scan.Cancel.Cancel();
            _leavingLocalImport=true;
            Close();
        }).Spaced(0,4,0,0).Put(actions);
        Modal(Loc.T("LocalImporting"),V(Paragraph(Loc.T("LocalImportClosing"),14),actions.Spaced(0,18)),
            490,()=>_closingLocalScan=null);
        _closingLocalScan=scan;
        return false;
    }
    private bool CanImportLocal=>!_shutting && !_choosingUsageMode && !_mini && !Overlay.IsVisible &&
        (!Store.PrivateProfile || _api.SignedIn);

    private Mix LocalFilesMix()=>new("local-files",Loc.T("LocalFiles"),"",_localTracks.Count,_localTracks,ListKind.Local);

    private void ConfigureLocalDrop()
    {
        // Explorer drops are distinct from the in-app playlist and selection gestures.
        AllowDrop=true;
        var caption=Text("",14,"Text",600);
        var hint=Card(H(Icon("file-music",19,"Signal").Spaced(0,0,10),caption),8,"Input",16);
        hint.HorizontalAlignment=HorizontalAlignment.Center;
        hint.VerticalAlignment=VerticalAlignment.Center;
        hint.IsHitTestVisible=false;
        hint.Visibility=Visibility.Collapsed;
        Grid.SetRowSpan(hint,3);
        Panel.SetZIndex(hint,100);
        Surface.Children.Add(hint);
        bool Accept(DragEventArgs e)=>CanImportLocal && !LocalImportBusy && e.Data.GetDataPresent(DataFormats.FileDrop,false) &&
            (e.AllowedEffects & DragDropEffects.Copy)!=0;
        void Hover(object sender,DragEventArgs e)
        {
            if(!Accept(e))return;
            if(hint.Visibility!=Visibility.Visible)
            {
                caption.Text=Loc.T("LocalDropHint");
                hint.Visibility=Visibility.Visible;
            }
            e.Effects=DragDropEffects.Copy;
            e.Handled=true;
        }
        PreviewDragEnter+=Hover;
        PreviewDragOver+=Hover;
        PreviewDragLeave+=(_,_)=>hint.Visibility=Visibility.Collapsed;
        PreviewDrop+=(_,e)=>
        {
            hint.Visibility=Visibility.Collapsed;
            if(!Accept(e) || e.Data.GetData(DataFormats.FileDrop,false) is not string[] {Length:>0} paths)return;
            e.Handled=true;
            e.Effects=DragDropEffects.Copy;
            ImportLocalPaths(paths);
        };
    }

    private void ChooseLocalFiles()=>Safe(()=>
    {
        if(LocalImportBusy){Navigate(Page.LocalFiles);return;}
        var dialog=new OpenFileDialog{Title=Loc.T("LocalAddFiles"),Multiselect=true,
            Filter=LocalMusicLibrary.FileDialogFilter,CheckFileExists=true,RestoreDirectory=true};
        if(dialog.ShowDialog(this)==true)ImportLocalPaths(dialog.FileNames);
    });

    private void ChooseLocalFolder()=>Safe(()=>
    {
        if(LocalImportBusy)return;
        var dialog=new OpenFolderDialog{Title=Loc.T("LocalFolderPicker"),Multiselect=true};
        if(dialog.ShowDialog(this)==true)ImportLocalPaths(dialog.FolderNames);
    });

    private void ImportLocalPaths(string[] paths)=>Run(()=>UpdateLocalFiles(paths));

    private void LocalFilesPage()
    {
        _activeList=null;
        DrawLocalFiles();
        if(_localWork==0 && (_lastLocalScan==0 || Environment.TickCount64-_lastLocalScan>15000))
            Run(()=>UpdateLocalFiles(automatic:true));
    }

    private void AdoptCachedLocalTracks(List<Track> tracks)
    {
        if(_localLoaded)return;
        AcceptLocalIndex(tracks);
        if(_page==Page.LocalFiles && tracks.Count!=0)DrawLocalFiles();
    }

    private async Task UpdateLocalFiles(string[]? paths=null,bool remove=false,bool automatic=false)
    {
        if(_shutting)return;
        if(_localScan is {} running)
        {
            if(automatic){_localRescan=true;return;}
            if(!running.Automatic){Notify(Loc.T("LocalImporting"));return;}
            running.Cancel.Cancel();
        }
        ++_localWork;
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(Life);
        var scan=new LocalScan(automatic,cancel){Visible=!automatic && !remove};
        _localScan=scan;
        if(!automatic)
        {
            _localSummary=null;
            _localWarning=false;
        }
        bool Current()=>!_shutting && ReferenceEquals(scan,_localScan);
        bool changed=false,success=false;
        try
        {
            if(paths!=null && !remove && _page!=Page.LocalFiles)Navigate(Page.LocalFiles);
            if(!automatic && !remove && _page==Page.LocalFiles)
            {
                if(paths!=null){_playlistFilter?.Clear();_localOrder=default;}
                DrawLocalFiles();
            }
            else _refreshLocalStatus?.Invoke();
            await ReadLocalIndex();
            if(!Current())return;
            cancel.Token.ThrowIfCancellationRequested();
            long start=Environment.TickCount64;
            var progress=new Progress<LocalScanProgress>(p=>
            {
                if(!Current() || cancel.IsCancellationRequested)return;
                scan.Progress=p;
                if(p.Batch is {Count:>0} batch)
                {
                    scan.Preview??=new List<Track>(_localTracks);
                    scan.Preview.AddRange(batch);
                    Covers.AddLocalTracks(batch);
                    if(_page==Page.LocalFiles)
                    {
                        AppendLocalRows(batch);
                        if(_localStatus!=null)_localStatus.Text=Format.Count(scan.Preview.Count);
                    }
                }
                scan.Visible|=Environment.TickCount64-start>=350;
                _refreshLocalStatus?.Invoke();
                LocalNavProgress(scan);
            });
            var snapshot=paths==null ? await _localMusic.RefreshAsync(cancel.Token,progress)
                : remove ? await _localMusic.RemoveAsync(paths,cancel.Token)
                : await _localMusic.ImportAsync(paths,cancel.Token,progress);
            if(!Current())return;
            success=true;
            _lastLocalScan=Environment.TickCount64;
            changed=!_localFolders.SequenceEqual(snapshot.Folders) || !_localTracks.SequenceEqual(snapshot.Tracks);
            _localFolders=snapshot.Folders;
            if(changed)AcceptLocalIndex(snapshot.Tracks);
            WatchLocalFolders();
            if(!automatic && !remove)
            {
                bool empty=paths!=null && snapshot.Added==0 && snapshot.Duplicates==0 &&
                    scan.Progress is not {Found:>0};
                _localWarning=empty;
                _localSummary=paths==null?Loc.T("LocalUpdated"):empty?Loc.T("LocalNoAudio"):
                    Loc.F("LocalImportDone",snapshot.Added.ToString("N0",Loc.Culture),snapshot.Duplicates.ToString("N0",Loc.Culture),
                        (snapshot.Skipped-snapshot.Duplicates).ToString("N0",Loc.Culture));
            }
            else if(automatic && snapshot.Added>0)
            {
                _localWarning=false;
                _localSummary=Loc.F("LocalImportDone",snapshot.Added.ToString("N0",Loc.Culture),0,snapshot.Skipped);
            }
        }
        catch(OperationCanceledException) when(cancel.IsCancellationRequested)
        {
            if(Current()){_localSummary=Loc.T("LocalScanCancelled");_localWarning=false;}
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException or AggregateException or System.Text.Json.JsonException)
        {
            if(Current()){_localSummary=Loc.T("LocalScanFailed");_localWarning=true;}
        }
        finally
        {
            --_localWork;
            if(Current())
            {
                _localScan=null;
                if(_closingLocalScan==scan)EndDialog();
                if(!success && scan.Preview!=null)Covers.SetLocalTracks(_localTracks);
                LocalNavProgress(null);
                if(_page==Page.LocalFiles)
                {
                    if(changed || !automatic || scan.Preview!=null)DrawLocalFiles();
                    else _refreshLocalStatus?.Invoke();
                }
                else if(!automatic && _localSummary!=null)Notify(_localSummary);
            }
            if(!_shutting && _localWork==0 && _localRescan)
            {
                _localRescan=false;
                if(_localFolders.Count>0)Run(()=>UpdateLocalFiles(automatic:true),true);
            }
        }
    }

    private void AppendLocalRows(IReadOnlyList<Track> batch)
    {
        // Append to the existing virtualized list. Replacing the list on each
        // progress callback used to cost O(n²) and discard the scroll position.
        if(_trackList?.ItemsSource is not ObservableCollection<TrackItem> items)
        {
            if(_playlistFilter is not {Text.Length:>0} || batch.Any(t=>t.Matches(_playlistFilter.Text.Trim())))
                DrawLocalFiles();
            return;
        }
        string query=_playlistFilter?.Text.Trim()??"";
        foreach(var song in batch)
        {
            if(query.Length>0 && !song.Matches(query))continue;
            _visibleTracks.Add(song);
            items.Add(new TrackItem(song,items.Count+1,song.Id==_current?.Id,false,false,true));
        }
    }

    private static int LocalPercent(LocalScanProgress p)=>p.Found==0?0:
        Math.Clamp((int)(100L*p.Processed/p.Found),0,100);

    private TextBlock? _localNavTitle;
    private void LocalNavProgress(LocalScan? scan)
    {
        var title=_localNavTitle ?? (_tabs.TryGetValue(Page.LocalFiles,out var tab)?tab.title:null);
        if(title==null)return;
        var suffix=scan is {Visible:true,Progress:{Discovering:false,Found:>0} p}
            ? "  ·  "+LocalPercent(p)+"%" : scan is {Visible:true} ? "…" : "";
        title.Text=Loc.T("LocalFiles")+suffix;
    }

    private void BuildLocalProgress(Panel container)
    {
        var area=GridOf("*","auto").Put(container);
        var progress=GridOf("* auto","auto auto auto").Spaced(0,0,0,15).Put(area);
        var top=GridOf("* auto").Put(progress);
        var caption=Text("",13.5,"Text",650).Put(top);
        var numbers=Text("",13,"Text",600).Spaced(12).Put(top,1);
        var bar=new ProgressBar{Style=(Style)FindResource("UpdateProgressBarStyle"),Height=4}.Spaced(0,8,0,6).Put(progress,0,1);
        var current=Text("",12,"Muted").Put(progress,0,2);
        var cancel=ActionButton(Loc.T("Cancel"),()=>_localScan?.Cancel.Cancel(),height:33).Spaced(18).Put(progress,1);
        Grid.SetRowSpan(cancel,3);
        AutomationProperties.SetAutomationId(cancel,"LocalCancelImport");
        AutomationProperties.SetAutomationId(bar,"LocalProgress");
        AutomationProperties.SetAutomationId(numbers,"LocalProgressNumbers");
        AutomationProperties.SetLiveSetting(numbers,AutomationLiveSetting.Polite);

        var summary=GridOf("auto * auto").Spaced(0,0,0,12).Put(area);
        Icon(_localWarning?"circle-alert":"check",17,_localWarning?"Signal":"Text").Spaced(0,0,9).Put(summary);
        var result=Paragraph("",13,"Text").Put(summary,1);
        AutomationProperties.SetAutomationId(result,"LocalImportResult");
        AutomationProperties.SetLiveSetting(result,AutomationLiveSetting.Polite);
        IconButton("x",Loc.T("Close"),()=>{_localSummary=null;_refreshLocalStatus?.Invoke();},15,28).Put(summary,2);
        _refreshLocalStatus=()=>
        {
            bool busy=_localScan is {Visible:true};
            progress.Visibility=busy?Visibility.Visible:Visibility.Collapsed;
            summary.Visibility=!busy && _localSummary!=null?Visibility.Visible:Visibility.Collapsed;
            if(!busy){result.Text=_localSummary??"";bar.IsIndeterminate=false;return;}
            var scan=_localScan!;
            var p=scan.Progress;
            bool counting=p is not {Discovering:false,Found:>0};
            int percent=counting?0:LocalPercent(p!);
            caption.Text=Loc.T(counting?"LocalScanning":percent==100?"LocalPreparing":"LocalImporting");
            numbers.Text=counting ? p is {Found:>0}?Loc.F("LocalFoundCount",p.Found.ToString("N0",Loc.Culture)):""
                : Loc.F("LocalScanProgress",p!.Processed.ToString("N0",Loc.Culture),p.Found.ToString("N0",Loc.Culture))+
                    "   ·   "+percent+"%";
            bar.IsIndeterminate=counting && !Store.Prefs.CompactAnimations;
            bar.Value=percent;
            current.Text=p?.Current??"";
            cancel.IsEnabled=!scan.Cancel.IsCancellationRequested;
        };
        _refreshLocalStatus();
    }

    private string LocalStatus()
    {
        if(_localScan?.Preview is {} preview)return Format.Count(preview.Count);
        if(_localTracks.Count==0)return Loc.T("LocalOnDevice");
        int missing=_localTracks.Count(t=>t.Unavailable);
        string time=PlaylistTime(_localTracks.Where(t=>!t.Unavailable));
        return Format.Count(_localTracks.Count)+(time.Length>0?"  ·  "+time:"")+
            (missing>0?"  ·  "+Loc.F("LocalMissingCount",missing):"");
    }

    private void DrawLocalFiles()
    {
        string filter=_playlistFilter?.Text??_restoringPage?.Filter??"";
        bool focused=_playlistFilter?.IsKeyboardFocusWithin==true;
        int caret=_playlistFilter?.CaretIndex??0;
        double offset=FindScroll(_trackList)?.VerticalOffset??0;
        _playlistFilter=null;
        _visibleTracks=[];
        _trackList=null;
        var actions=new WrapPanel{VerticalAlignment=VerticalAlignment.Center};
        void ButtonId(Button b,string id)
        {
            AutomationProperties.SetAutomationId(b,id);
            b.IsEnabled=!LocalImportBusy;
            b.Spaced(0,2,8,2).Put(actions);
        }
        var add=PlaylistPill(Loc.T("LocalAddFiles"),ChooseLocalFiles,"plus",_localTracks.Count==0);
        AutomationProperties.SetAcceleratorKey(add,"Ctrl+O");
        add.ToolTip=Loc.T("LocalAddFiles")+"  ·  Ctrl+O";
        ButtonId(add,"LocalAddFiles");
        ButtonId(PlaylistPill(Loc.T("LocalAddFolder"),ChooseLocalFolder,"folder-plus"),"LocalAddFolder");
        if(LocalDisplay.Count>0 || _localFolders.Count>0)
            ButtonId(IconButton("refresh-cw",Loc.T("Refresh"),()=>Run(()=>UpdateLocalFiles()),17),"LocalRefresh");
        if(_localFolders.Count>0)
            ButtonId(IconButton("folder",Loc.T("LocalManageFolders"),ManageLocalFolders,18),"LocalManageFolders");

        _localStatus=Paragraph(LocalStatus(),12.5,"Muted");
        bool firstImport=LocalOnly && !LocalImportBusy && LocalDisplay.Count==0 && _localFolders.Count==0;
        var page=Screen(Loc.T("LocalFiles"),null,firstImport?null:actions,_localStatus);
        AutomationProperties.SetLiveSetting(_localStatus,AutomationLiveSetting.Polite);
        var content=GridOf("*","auto *").Put(page,0,1);
        BuildLocalProgress(content);
        if(LocalDisplay.Count==0)
        {
            if(!LocalImportBusy)Empty(Loc.T("LocalEmptyTitle"),Loc.T("LocalDropHint"),"file-music",
                firstImport?actions:null).Put(content,0,1);
            return;
        }
        var body=GridOf("*","auto *").Put(content,0,1);
        var tools=GridOf("auto *","auto auto").Spaced(0,1,0,12).Put(body);
        var controls=new WrapPanel().Put(tools);
        var play=PlaylistPill(Loc.T("Play"),()=>PlayLocalFiles(false),"play",true).Put(controls);
        var shuffle=PlaylistPill(Loc.T("Shuffle"),()=>PlayLocalFiles(true),"shuffle").Spaced(10,0,0,4).Put(controls);
        AutomationProperties.SetAutomationId(play,"LocalPlay");
        AutomationProperties.SetAutomationId(shuffle,"LocalShuffle");
        if(GameIntegrationEnabled)
        {
            bool added=Store.Stations.Any(s=>s.Id==LocalStationId);
            var radio=PlaylistPill(Loc.T(added?"LocalInRadio":Store.IsStationDisabled(LocalStationId)?"EnableInGame":"AddToRadio"),
                AddLocalStation,"radio").Spaced(10,0,0,4).Put(controls);
            radio.IsEnabled=!LocalImportBusy && (_localStationSongs.Count>0 || added);
            radio.ToolTip=added?LocalStationName+"  ·  "+Loc.T("ManageRadio"):Loc.T("LocalRadioHint");
            AutomationProperties.SetAutomationId(radio,"LocalAddRadio");
        }
        var search=FilterBox(Loc.T("FindATrack"),out var input).Put(tools,1);
        // Keep the search on the transport row if the translated labels fit.
        // The game view also has a radio action and keeps its full-width filter.
        controls.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
        double inlineWidth=controls.DesiredSize.Width+284;
        void FitToolbar(double width)
        {
            bool inline=LocalOnly && width>=inlineWidth;
            Grid.SetColumnSpan(controls,inline?1:2);
            Grid.SetRow(search,inline?0:1);
            Grid.SetColumn(search,inline?1:0);
            Grid.SetColumnSpan(search,inline?1:2);
            search.Margin=inline?new Thickness(20,0,0,0):new Thickness(0,12,0,0);
        }
        tools.SizeChanged+=(_,e)=>{if(e.WidthChanged)FitToolbar(e.NewSize.Width);};
        FitToolbar(Body.ActualWidth);
        _playlistFilter=input;
        input.Text=filter;
        void Render(TrackOrder order)
        {
            if(_page!=Page.LocalFiles || !ReferenceEquals(_playlistFilter,input))return;
            _localOrder=order;
            var query=input.Text.Trim();
            var shown=query.Length==0?LocalDisplay:LocalDisplay.Where(t=>t.Matches(query)).ToList();
            TrackTable(body,order.Apply(shown),Loc.T("NoResults"),1,showDate:true,order:order,resort:Render);
            play.IsEnabled=shuffle.IsEnabled=shown.Any(t=>!t.Unavailable);
        }
        input.TextChanged+=(_,_)=>Render(_localOrder);
        Render(_localOrder);
        if(focused)input.Loaded+=(_,_)=>{if(ReferenceEquals(input,_playlistFilter)){input.Focus();input.CaretIndex=Math.Min(input.Text.Length,caret);}};
        if(_trackList is {} view && offset>0)view.Loaded+=(_,_)=>FindScroll(view)?.ScrollToVerticalOffset(offset);
    }

    private void PlayLocalFiles(bool shuffle)
    {
        if(_page!=Page.LocalFiles)return;
        var rows=_visibleTracks.Where(IsTrackAvailable).ToList();
        if(rows.Count==0){Notify(Loc.T("LocalTrackMissing"));return;}
        if(_link.Connected)
        {
            var selected=Store.Stations.FirstOrDefault(s=>s.Id==LocalStationId);
            if(selected==null){AddLocalStation();return;}
            if(selected.Shuffle!=shuffle)ToggleStationShuffle(LocalStationId,shuffle);
            TuneLocalStationInGame(shuffle?rows[Random.Shared.Next(rows.Count)]:rows[0]);
            return;
        }
        if(GameAudio){Notify(Loc.T("LocalDesktopOnly"));return;}
        if(Store.Prefs.Shuffle!=shuffle){Store.Prefs.Shuffle=shuffle;SaveSoon();UpdateOrder();}
        var source=LocalFilesMix();
        PlaySelection(shuffle?PickShuffleStart(rows,source):rows[0],rows,shuffle,source);
    }

    private void ManageLocalFolders()
    {
        var list=V();
        foreach(string folder in _localFolders)
        {
            var row=GridOf("34 * 36").Spaced(0,3,0,3).Put(list);
            Icon("folder",19,"Muted").Put(row);
            var label=Text(folder,13,"Text",550).Tip(folder).Put(row,1);
            label.VerticalAlignment=VerticalAlignment.Center;
            label.TextTrimming=TextTrimming.CharacterEllipsis;
            IconButton("circle-minus",Loc.T("Remove"),()=>
            {
                EndDialog();
                Confirm(Loc.T("LocalRemove"),folder+"\n\n"+Loc.T("LocalRemoveFolderHint"),Loc.T("Remove"),
                    ()=>Run(()=>UpdateLocalFiles([folder],remove:true)));
            },17).Put(row,2);
        }
        var scroll=Scroll(list);
        scroll.MaxHeight=300;
        var view=GameIntegrationEnabled && OnWheel(LocalStationId)
            ? V(Paragraph(Loc.T("LocalRadioEmptyFolder")).Spaced(0,0,0,12),scroll)
            : V(scroll);
        Modal(Loc.T("LocalManageFolders"),view,520);
    }

    private void RemoveLocalTracks(IEnumerable<Track> songs)
    {
        string[] paths=songs.Where(t=>t.IsLocal).Select(t=>t.LocalPath!).ToArray();
        if(paths.Length==0)return;
        Confirm(Loc.T("LocalRemove"),Format.Count(paths.Length)+"\n\n"+Loc.T("LocalRemoveHint"),Loc.T("Remove"),
            ()=>Run(()=>UpdateLocalFiles(paths,remove:true)));
    }

    private void ShowLocalFile(Track track)=>Run(async()=>
    {
        if(track.LocalPath is not {} path || !await Task.Run(()=>LocalMusicLibrary.IsReadableLocalFile(path),Life))
        {Notify(Loc.T("LocalTrackMissing"));return;}
        if(_shutting)return;
        var start=new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe"))
            {UseShellExecute=false};
        start.ArgumentList.Add("/select,");
        start.ArgumentList.Add(path);
        Process.Start(start)?.Dispose();
    });

    private void SyncLocalQueue()
    {
        if(!_queue.Any(t=>t.IsLocal) && !_originalOrder.Any(t=>t.IsLocal))return;
        var cache=_localTracks.Where(t=>!t.Unavailable).ToDictionary(t=>t.Id);
        if(_playbackOrigin is {Kind:ListKind.Local,Id:"local-files"})_playbackOrigin=LocalFilesMix();
        bool Removed(Track t)=>t.IsLocal && !cache.ContainsKey(t.Id);
        _queueIndex-=_queue.Take(_queueIndex+1).Count(Removed);
        foreach(var list in new[]{_queue,_originalOrder})
        {
            list.RemoveAll(Removed);
            for(int i=0;i<list.Count;i++)
                if(list[i].IsLocal)list[i]=cache[list[i].Id];
        }
        CompleteSingleShuffle();
        if(_page==Page.Queue)QueuePage();
        RefreshNowPanel();
        RefreshTaskbarTransport();
    }
}

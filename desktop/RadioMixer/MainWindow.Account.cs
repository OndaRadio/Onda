using RadioMixer.Updates;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private bool _checking;
    private bool _revokedModalOpen;
    private int _signInSeq;
    private UpdateStatus? _update;
    private Task<bool?>? _tidalService;
    private DateTimeOffset _tidalChecked;
    internal bool CheckPublicServiceInTest { get; init; }

    private RadioMixer.Personal.BrokerAuthHeaders? CreateBrokerHeaders(HttpMethod method, Uri url, string? dpopNonce) =>
        Volatile.Read(ref _api) is { Personal: false } a && a.CreateDpopHeadersFor(method, url, dpopNonce) is { } h
            ? new RadioMixer.Personal.BrokerAuthHeaders(h.Scheme, h.Parameter, h.DpopProof)
            : null;

    private void HandleClientVersionRevoked(ClientVersionRevokedException ex)
    {
        if (_shutting) return;
        // Preserve the saved Google session on disk; trigger signed updater check so the user
        // resumes seamlessly after updating.
        if (!Store.PrivateProfile && LauncherUpdater.IsConfigured && !_checking && _update?.State != UpdateState.Ready)
            Run(() => CheckUpdates(auto: true, forceDownload: true), silent: true);
        if (_revokedModalOpen)
        {
            Notify(ex.Message);
            return;
        }
        _revokedModalOpen = true;
        var actions = new List<UIElement> { ActionButton(Loc.T("Close"), EndDialog).Spaced(0, 0, 8) };
        if (!Store.PrivateProfile && LauncherUpdater.IsConfigured)
        {
            bool ready = _update?.State == UpdateState.Ready;
            actions.Add(ActionButton(ready ? Loc.T("Restart") : Loc.T("OpenUpdates"), () =>
            {
                EndDialog();
                if (_update?.State == UpdateState.Ready) Run(() => CheckUpdates(false));
                else
                {
                    Navigate(Page.Settings);
                    if (!_checking) Run(() => CheckUpdates(auto: false, forceDownload: true));
                }
            }, ready ? "rotate-cw" : "download", "Text"));
        }
        var row = H(actions.ToArray());
        row.HorizontalAlignment = HorizontalAlignment.Right;
        Modal(Loc.T("UpdateRequiredTitle"),
            V(Paragraph(ex.Message, 14, "Text"),
              Paragraph(Loc.T("UpdateRequiredDetails"), 13, "Muted").Spaced(0, 8),
              row.Spaced(0, 22)),
            onClose: () => _revokedModalOpen = false);
    }

#if RADIO_MIXER_PUBLIC_BUILD
    private void ApplyCustomServerOrigin()
    {
        ChangeProfile();
        StopDesktop();
        if (!_api.Personal) _api.Dispose();
        _api = new MixerApi(Store.ClientOrigin) { SitePlayback = Store.SiteProfile };
        _library = [];
        Welcome.Content = null;
        DisplayAccount();
        if (_page == Page.Settings) SettingsPage();
    }
#endif
    private async Task ShowTidalAvailability(TextBlock caption,TextBlock detail)
    {
        if(_shutting || _isolated&&!CheckPublicServiceInTest)return;
        if(_tidalService==null || DateTimeOffset.UtcNow-_tidalChecked>TimeSpan.FromMinutes(2))
        {
            _tidalChecked=DateTimeOffset.UtcNow;
            _tidalService=PersonalHost.Published(Life);
        }
        var query=_tidalService;
        var status=await query;
        if(_shutting || !ReferenceEquals(_tidalService,query))return;
        if(status==false)
        {
            detail.Text=Loc.T("LinkNotEnabled");
            caption.Text=Loc.T("CheckTidalAccess");
        }
        else
        {
            detail.Text=Loc.T("LibraryConnectionInfo");
            caption.Text=Loc.T("LinkTidalAccount");
        }
    }
    private string? _progressText;
    private TextBlock? _updateLabel;
    private TextBlock? _accountName, _companionName;
    private void FitAccountNames()
    {
        if(_accountName==null)return;
        var paired=_companionName!=null;
        var room=AccountBtn.MaxWidth-AccountBtn.Padding.Left-AccountBtn.Padding.Right;
        _accountName.MaxWidth=Math.Clamp(room-(paired?49:25),0,100);
        _accountName.Visibility=room<(paired?114:69)?Visibility.Collapsed:Visibility.Visible;
        if(_companionName!=null)_companionName.Visibility=_accountName.Visibility;
    }
    private void DisplayAccount()
    {
        UpdateLibraryView();
        UpdateFavoriteIcon();
        UpdateWelcome();
        if(Store.PrivateProfile)
        {
            var linked=_api.SignedIn?Visibility.Visible:Visibility.Collapsed;
            Nav.Visibility=SearchBorder.Visibility=CompactButton.Visibility=RadioFooter.Visibility=linked;
            PlayerRow.Height=new GridLength(_api.SignedIn?76:0);
        }
        SetZoom();
        RefreshSidebar();
        RefreshHistoryButtons();
        _accountName=_companionName=null;
        AccountBtn.IsEnabled=!_restoringProfile;
        if(_api.SignedIn && _api.User!=null)
        {
            var name=_accountName=Text(_api.User.Name.Split(' ')[0],13,"Text",600);
            if(TidalLinked && _tidal?.User is {} tInfo && SpotifyLinked)
            {
                var content=GridOf("auto * auto auto");
                Google(16).Spaced(0,0,8).Put(content);
                name.Put(content,1);
                Tidal(14).Spaced(8,0,4).Put(content,2);
                Spotify(14).Spaced(4,0,0).Put(content,3);
                AccountBtn.Content=content;
            }
            else if(TidalLinked && _tidal?.User is {} tInfoOnly)
            {
                var content=GridOf("auto * auto *");
                Google(16).Spaced(0,0,8).Put(content);
                name.Put(content,1);
                Tidal(15).Spaced(8,0,4).Put(content,2);
                _companionName=Text(tInfoOnly.Name,12,TidalWritable?"Signal":"Muted",600).Put(content,3);
                AccountBtn.Content=content;
            }
            else if(SpotifyLinked)
            {
                var content=GridOf("auto * auto *");
                Google(16).Spaced(0,0,8).Put(content);
                name.Put(content,1);
                Spotify(15).Spaced(8,0,4).Put(content,2);
                _companionName=Text(SpotifyDisplayName,12,"Signal",600).Put(content,3);
                AccountBtn.Content=content;
            }
            else AccountBtn.Content=H(Google(16).Spaced(0,0,8),name);
            var tipParts=new List<string>{_api.User.Name+" ("+_api.User.Email+")"};
            if(TidalLinked)tipParts.Add($"TIDAL: {_tidal!.User!.Name} ({(TidalWritable?Loc.T("SyncOn"):Loc.T("ReadOnly"))})");
            if(SpotifyLinked)tipParts.Add($"Spotify: {SpotifyDisplayName} ({Loc.T("SyncOn")})");
            if(!TidalLinked && !SpotifyLinked)tipParts.Add("ONDA");
            AccountBtn.ToolTip=string.Join(" · ",tipParts);
        }
        else if(_restoringProfile)
        {
            _accountName=Text(Loc.T("Loading"),13,"Muted",550);
            AccountBtn.Content=H(Icon("circle-user-round",19,"Muted").Spaced(0,0,8),_accountName);
            AccountBtn.ToolTip=_accountName.Text;
        }
        else
        {
            _accountName=Text(Loc.T("SignIn"),13,"Text",600);
            AccountBtn.Content=H(Icon("circle-user-round",19,"Text").Spaced(0,0,8),_accountName);
            AccountBtn.ToolTip=Store.PrivateProfile?Loc.T("SignInWithTidal"):Loc.T("SignInWithGoogle");
        }
        FitAccountNames();
    }
    private void Account()
    {
        if(_restoringProfile){Notify(Loc.T("Loading"));return;}
        if(_tidalConnecting){Notify(Loc.T("LoadingTidalLibrary"));return;}
        if(_spotifyConnecting){Notify(Loc.T("LoadingSpotifyLibrary"));return;}
        if(_signingIn)return;
        if(Welcome.IsVisible){Welcome.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));return;}
        var scroller=Scroll(AccountChoices());
        scroller.MaxHeight=480;
        Modal(_api.SignedIn?Loc.T("YourAccount"):Loc.T("SignInToRadioMixer"),scroller,487);
    }
    // A saved provider account is not a signed-in ONDA profile.
    private bool GoogleReady => !Store.PrivateProfile && !_restoringProfile && _api is { Personal:false, SignedIn:true };
    private string? SpotifyLinkBlock => !GoogleReady ? Loc.T("SpotifyNeedsGoogle")
        : TidalLinked ? Loc.T("UnlinkTidalToLinkSpotify") : _tidalConnecting ? Loc.T("LoadingTidalLibrary") : null;
    private string? TidalLinkBlock => !Store.PrivateProfile && !GoogleReady ? Loc.T("TidalNeedsGoogle")
        : SpotifyLinked ? Loc.T("UnlinkSpotifyToLinkTidal") : _spotifyConnecting ? Loc.T("LoadingSpotifyLibrary") : null;

    private static void ApplyLinkBlock(Button button,string? reason)
    {
        if(reason==null)return;
        button.IsEnabled=false;
        button.ToolTip=reason;
        ToolTipService.SetShowOnDisabled(button,true);
        System.Windows.Automation.AutomationProperties.SetHelpText(button,reason);
    }

    // Both startup and manual Google sign-in wait for the verified ONDA profile.
    private void RestoreLinkedLibrary()
    {
        if(_isolated && !_api.InjectedTransport)return;
        if(!GoogleReady || _shutting || _signingIn || _tidalConnecting || _spotifyConnecting || TidalLinked || SpotifyLinked)return;
        if(File.Exists(Store.SpotifyUserFile))
            Run(RestoreSpotifyCompanion,true);
        else if(!_isolated && PersonalHost.HasSavedProfile)
            Run(()=>ConnectTidalCompanion(false),true);
    }

    private enum SignInProvider { Google, Spotify, Tidal }

    private StackPanel AccountChoices(bool welcome=false)
    {
        var panel=V();
        Grid.SetIsSharedSizeScope(panel,true);
        if(!Store.PrivateProfile)
        {
            if(_api.SignedIn && _api.User is {} user)
            {
                var identity=GridOf("50 * auto");
                Google(23).Put(identity);
                V(Text(user.Name,15,"Text",650),Text(Loc.T("StreamingActive")+user.Email,12,"Muted").Spaced(0,4)).Spaced(0,0,12).Put(identity,1);
                IconButton("log-out",Loc.T("SignOutOfGoogle"),()=>{EndDialog();Confirm(Loc.T("SignOutOfGoogle"),Loc.T("ConfirmGoogleSignOut"),Loc.T("SignOut"),Logout);}).Put(identity,2);
                identity.Put(panel);
                Line().Spaced(0,19,0,20).Put(panel);
            }
            else Paragraph(Loc.T(GameIntegrationEnabled?"SignInToStreamOnWindows":"MusicSignInHint"),14).Spaced(0,0,0,18).Put(panel);
        }
        Button Choice(SignInProvider provider,string heading,string detail,string action,Action callback,string? block=null)
        {
            var size=welcome?24:20;
            var mark=provider switch
            {
                SignInProvider.Spotify=>Spotify(size),
                SignInProvider.Tidal=>Tidal(size),
                _=>Google(20)
            };
            if(welcome)return WelcomeProfile(provider,mark,heading,block??detail,action,callback,block!=null);
            var g=GridOf("42 * 22","auto");
            if(provider!=SignInProvider.Google)g.RowDefinitions[0].SharedSizeGroup="LibraryAccount";
            var left=Card(mark,8,"#191A1D").SizeTo(34,34);
            left.VerticalAlignment=VerticalAlignment.Center;left.HorizontalAlignment=HorizontalAlignment.Left;left.Put(g);
            var description=Paragraph(block??detail,12,block!=null?"Text":"#A8A9AF");
            var title=Paragraph(heading,14,"Text",650);
            var texts=V(title,description.Spaced(0,2,0,0));
            texts.VerticalAlignment=VerticalAlignment.Center;
            texts.Spaced(2,0,8).Put(g,1);
            var rightIcon=Icon(block!=null?"lock-keyhole":"arrow-up-right",16,block!=null?"Text":"Muted");
            rightIcon.VerticalAlignment=VerticalAlignment.Center;
            rightIcon.Put(g,2);
            var b=ButtonOf(g,block==null?callback:null);
            System.Windows.Automation.AutomationProperties.SetAutomationId(b,provider+"SignIn");
            System.Windows.Automation.AutomationProperties.SetName(b,heading);
            System.Windows.Automation.AutomationProperties.SetHelpText(b,description.Text);
            b.HorizontalContentAlignment=HorizontalAlignment.Stretch;b.Padding=new Thickness(12,10,12,10);
            b.Background=BrushFor(block!=null?"#1D1E21":"#27282B");b.BorderThickness=new Thickness(1);
            b.BorderBrush=BrushFor("#35363B");
            ApplyLinkBlock(b,block);
            return b;
        }
        if(Store.PrivateProfile)
        {
            if(_api.SignedIn && _api.User is {} pUser)
            {
                var identity=GridOf("50 * auto");
                Tidal(23).Put(identity);
                V(Text(pUser.Name,15,"Text",650),Text(Loc.T("PrivateProfile"),12,"Muted").Spaced(0,4)).Spaced(0,0,12).Put(identity,1);
                IconButton("log-out",Loc.T("SignOut"),()=>{EndDialog();Confirm(Loc.T("SignOut"),Loc.T("UnlinkTidalConfirmation"),Loc.T("SignOut"),Logout);}).Put(identity,2);
                identity.Put(panel);
            }
            else
            {
                Choice(SignInProvider.Tidal,Loc.T("SignInWithTidal"),Loc.T("TidalSyncDescription"),Loc.T("SignInWithTidal"),
                    ()=>{EndDialog();Run(()=>StartPersonal(true));}).Put(panel);
            }
            AccountFooter(welcome).Put(panel);
            return panel;
        }
        if(!_api.SignedIn)
        {
            Choice(SignInProvider.Google,Loc.T("SignInWithGoogle"),Loc.T("GoogleStreamingDescription"),Loc.T("ContinueWithGoogle"),
                ()=>{EndDialog();LoginGoogle();}).Put(panel);
        }
        // The welcome screen and account panel share the same order and lock rules.
        if(SpotifyLinked)
        {
            var sRow=GridOf("46 * auto");
            Spotify(24).Put(sRow);
            V(Text("Spotify  ·  "+SpotifyDisplayName,14.5,"Text",650),
                Text(Loc.F("SpotifyProfileSynced",SpotifySyncStatusLabel),12,"Muted").Spaced(0,3))
                .Spaced(0,0,10).Put(sRow,1);
            IconButton("unlink",Loc.T("UnlinkSpotifyAccount"),()=>{EndDialog();Confirm(Loc.T("UnlinkSpotifyAccount"),Loc.T("UnlinkSpotifyConfirmation"),Loc.T("Unlink"),DisconnectSpotifyCompanion);}).Put(sRow,2);
            sRow.Put(panel);
        }
        else
        {
            Choice(SignInProvider.Spotify,Loc.T("LinkSpotifyAccount"),Loc.T("SpotifySyncDescription"),
                Loc.T("LinkSpotify"),()=>{EndDialog();ConnectSpotifyCompanion();},SpotifyLinkBlock)
                .Spaced(0,welcome||_api.SignedIn?0:10).Put(panel);
        }
        if(!welcome)Line().Spaced(0,12,0,12).Put(panel);
        if(TidalLinked && _tidal?.User is {} tUser)
        {
            var tRow=GridOf("46 * auto");
            Tidal(24).Put(tRow);
            string syncSub=TidalWritable
                ? Loc.F("ProfileSynced",TidalSyncStatusLabel)
                : Loc.F("ProfileReadOnly",TidalSyncStatusLabel);
            V(Text("TIDAL  ·  "+tUser.Name,14.5,"Text",650),
                Text(syncSub,12,"Muted").Spaced(0,3))
                .Spaced(0,0,10).Put(tRow,1);
            IconButton("unlink",Loc.T("UnlinkOrSwitchTidalAccount"),()=>{EndDialog();Confirm(Loc.T("UnlinkTidalAccount"),Loc.T("UnlinkTidalConfirmation"),Loc.T("Unlink"),DisconnectTidalCompanion);}).Put(tRow,2);
            tRow.Put(panel);
            if(_tidal.UsesV2)
                ActionButton(Loc.T("ReconnectTidalAccount"),()=>{EndDialog();Run(async()=>{await DisconnectTidalForUpgradeAsync();await ConnectTidalCompanion(true);});},"refresh-cw","Text").Spaced(0,12).Put(panel);
            else if(NeedsTidalWriteConsent)
                ActionButton(Loc.T("SyncLikesAndPlaylists"),()=>RequestTidalAccess(),"arrow-up-right","Text").Spaced(0,12).Put(panel);
        }
        else
        {
            Choice(SignInProvider.Tidal,Loc.T("LinkTidalAccount"),Loc.T("TidalSyncDescription"),
                Loc.T("LinkTidal"),()=>{EndDialog();Run(()=>ConnectTidalCompanion(true));},TidalLinkBlock)
                .Put(panel);
        }
        AccountFooter(welcome).Put(panel);
        return panel;
    }
    private bool CanLogin(bool personal)
    {
        if(Store.PrivateProfile&&!personal)return false;
        if(Store.InvalidConfig){Notify(Store.Warning??Loc.T("InvalidConfiguration"));return false;}
        if(_link.Connected && Store.IsPersonal!=personal)
        {Notify(Loc.T("CloseGameBeforeSwitch"));return false;}
        return true;
    }
    private void ShowGoogleWaitingDialog()
    {
        var instructions=GridOf("auto *");
        Google(30).Spaced(0,0,16).Put(instructions);
        Paragraph(Loc.T("ChooseGoogleProfile"),14,"#C5C5C5").Put(instructions,1);
        var cancel=ActionButton(Loc.T("Cancel"),EndDialog,tone:"Base",height:44);
        cancel.BorderBrush=BrushFor("#686868");
        cancel.BorderThickness=new Thickness(1);

        var background=Dialog.Background;
        Dialog.Background=BrushFor("Base");
        Modal(Loc.T("ContinueInBrowser"),V(instructions,cancel.Spaced(0,24)),onClose:()=>Dialog.Background=background,dismissOnBackdrop:false);
        cancel.Focus();
    }
    // The WPF integration check stops on the local landing page. In the actual application
    // all Google sign-ins always open through the Windows default browser.
    internal Action<Uri>? TestLoginBrowser { get; init; }
    private void LoginGoogle()
    {
        if(_signingIn||!CanLogin(false))return;
#if RADIO_MIXER_PUBLIC_BUILD
        if(string.IsNullOrEmpty(Store.AccountOrigin))
        {
            Notify(Loc.T("ConfigureBackendServerFirst"));
            return;
        }
#endif
        Run(async()=>{
            int signInToken=++_signInSeq;
            _signingIn=true;
            var handle=_dialogTask=CancellationTokenSource.CreateLinkedTokenSource(Life);
            var token=handle.Token;
            ShowGoogleWaitingDialog();
            var candidate=new MixerApi(Store.AccountOrigin){SitePlayback=Store.SiteProfile};
            try
            {
                // On startup a rejected or unreachable session was already tried. A click on
                // "Accedi" must start a fresh browser sign-in, not repeat the same failed restore.
                var old=Store.IsPersonal?Store.ReadSession():null;
                if(old!=null)
                {
                    try
                    {
                        await candidate.Restore(old,token);
                        if(candidate.RefreshedSession is {} refreshed)Store.SaveSession(refreshed);
                    }
                    catch(ClientVersionRevokedException){throw;}
                    catch(HttpRequestException ex)when(candidate.RejectedSession(ex)){Store.ForgetSession();}
                    catch(Exception ex)when(!token.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or HumanError or JsonException){}
                }
                if(!candidate.SignedIn)
                {
                    bool legacyProfile=!Store.IsPersonal && !Store.PrivateProfile && !Store.InvalidConfig &&
                        Store.AccountOrigin==Endpoints.Protected && !Store.Config.ContainsKey("launcher_profile");
                    var session=await candidate.Google(token,_isolated ? TestLoginBrowser ?? throw new InvalidOperationException() : null,
                        preferSite:legacyProfile);
                    token.ThrowIfCancellationRequested();
                    Store.SaveSession(session);
                }
                token.ThrowIfCancellationRequested();
                await ActivateProfile(candidate,ProfileMode.Community);
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested){}
            catch(ClientVersionRevokedException revoked) when(!token.IsCancellationRequested)
            {
                EndDialog();
                HandleClientVersionRevoked(revoked);
            }
            catch(SiteLoginOffered) when(!token.IsCancellationRequested)
            {
                EndDialog();
                Confirm(Loc.T("WebsiteSignInMessage"),
                    Loc.T(GameIntegrationEnabled?"SiteLoginExplanation":"MusicSignInHint"),
                    Loc.T("UseGoogleOnTheWebsite"),UseSiteProfile);
            }
            catch(Exception ex)
            {
                if(token.IsCancellationRequested)return;
                EndDialog();
                var explanation=ex switch {
                    OperationCanceledException => Loc.T("SignInTimedOutStartAgain"),
                    HttpRequestException { StatusCode: HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotFound } => Loc.T("GoogleDisabled"),
                    HttpRequestException { StatusCode: null } => Loc.T("WebsiteUnreachable"),
                    _=>Friendly.Error(ex)
                };
                LoginWarning(Loc.T("RadioMixerSignIn"),explanation,LoginGoogle);
            }
            finally
            {
                if(!ReferenceEquals(candidate,_api))candidate.Dispose();
                if(ReferenceEquals(_dialogTask,handle))EndDialog();
                if(signInToken==_signInSeq)_signingIn=false;
            }
        });
    }
    private void UseSiteProfile()
    {
        if(_signingIn||!CanLogin(false)||Store.Prefs.Community!=Endpoints.Protected)return;
        Store.SaveConfig(c=>c["launcher_profile"]="site");
        if(!Store.IsPersonal)
        {
            ChangeProfile();StopDesktop();_api.Dispose();_api=new MixerApi(Store.ClientOrigin){SitePlayback=Store.SiteProfile};
            _library=[];DisplayAccount();
        }
        LoginGoogle();
    }
    private void LoginWarning(string title,string body,Action retry)
    {
        Modal(title,V(Paragraph(body,14),H(ActionButton(Loc.T("Back"),()=>{EndDialog();Account();}),
            ActionButton(Loc.T("Retry"),()=>{EndDialog();retry();},"refresh-cw","Text").Spaced(10)).Spaced(0,22)));
    }
    private async Task StartPersonal(bool interactive)
    {
        if(_signingIn||!CanLogin(true))return;
        int signInToken=++_signInSeq;
        _signingIn=true;
        var handle=CancellationTokenSource.CreateLinkedTokenSource(Life);
        var token=handle.Token;
        if(interactive)
        {
            _dialogTask=handle;
            Modal(Loc.T("LinkTidal"),V(Paragraph(DesktopProfile.DeviceLogin?Loc.T("CheckingTidalDeviceLink"):Loc.T("PreparingToLinkYourAccount"),14),ActionButton(Loc.T("Cancel"),EndDialog).Spaced(0,20)),dismissOnBackdrop:false);
        }
        MixerApi? local=null;
        bool pending=false;
        try
        {
            local=await _personal.Start(token);
            if(Store.PrivateProfile && Store.Prefs.PendingPersonalLogout)
            {
                // Finish any interrupted sign-out before restoring the profile.
                await local.Logout(token);
                Store.Prefs.PendingPersonalLogout=false;
                Store.SavePreferences();
            }
            var result=await _personal.Query(interactive,token);
            token.ThrowIfCancellationRequested();
            if(result.State=="pending" && interactive)
            {
                pending=true;
                var panel=V(Paragraph(Loc.T("AuthorizeInBrowser"),14));
                if(result.Code.Length>0)Text(result.Code,30,"Signal",750).Spaced(0,21).Put(panel);
                ActionButton(Loc.T("Cancel"),EndDialog).Spaced(0,20).Put(panel);
                Modal(Loc.T("ConfirmOnTidal"),panel,dismissOnBackdrop:false);
                while(result.State=="pending")
                {await Task.Delay(1800,token);result=await _personal.Query(false,token);}
                pending=false;
            }
            token.ThrowIfCancellationRequested();
            if(result.State=="connected")
            {
                _tidalService=null;
                await ActivateProfile(local,ProfileMode.Personal,interactive);
            }
            else
            {
                if(!interactive && Store.IsPersonal)
                {
                    if(!ReferenceEquals(_api,local))_api.Dispose();
                    _api=local; DisplayAccount();
                    if(!Store.PrivateProfile)Notify(Loc.T("ChooseTidalOrOnda"));
                    else if(result.State is "expired" or "unconfigured" or "error")Notify(result.Message);
                    return;
                }
                EndDialog();
                if(result.State=="unconfigured"&&!Store.PrivateProfile)
                {
                    _tidalService=Task.FromResult<bool?>(false);_tidalChecked=DateTimeOffset.UtcNow;
                    var info=V(Tidal(42).Spaced(0,0,0,15),
                        Paragraph(result.Message.Length>0?result.Message:Loc.T("EnablePersonalTidal"),14),
                        Paragraph(Loc.T("GoogleImportInfo"),13).Spaced(0,10),
                        H(ActionButton(Loc.T("Retry"),()=>{EndDialog();Run(()=>StartPersonal(true));},"refresh-cw"),
                          ActionButton(_api.SignedIn&&!Store.IsPersonal?Loc.T("ImportPlaylist"):Loc.T("ContinueWithGoogle"),
                            ()=>{EndDialog();if(_api.SignedIn&&!Store.IsPersonal)ImportDialog();else LoginGoogle();},null,"Text").Spaced(10)).Spaced(0,24));
                    Modal(Loc.T("PersonalTidal"),info);
                }
                else LoginWarning(Loc.T("TidalConnection"),result.Message.Length>0?result.Message:Loc.T("AuthorizationIncomplete"),()=>Run(()=>StartPersonal(true)));
            }
        }
        catch(OperationCanceledException)when(token.IsCancellationRequested){}
        catch(Exception ex)
        {
            if(!interactive){Notify(Loc.T("PersonalServiceUnavailable"));return;}
            if(token.IsCancellationRequested)return;
            EndDialog();LoginWarning(Loc.T("TidalConnection"),Friendly.Error(ex),()=>Run(()=>StartPersonal(true)));
        }
        finally
        {
            if(pending&&local!=null&&!_shutting)try{await local.Call("/personal/logout",Life,HttpMethod.Post);}catch(Exception){}
            if(interactive && ReferenceEquals(_dialogTask,handle))EndDialog();
            else if(!interactive)handle.Dispose();
            if(signInToken==_signInSeq)_signingIn=false;
        }
    }
    private async Task ActivateProfile(MixerApi candidate,ProfileMode mode,bool show=true)
    {
        if(!CanLogin(mode==ProfileMode.Personal)){EndDialog();return;}
        var old=_api;
        var switching=Store.Mode!=mode || Store.LibraryOnly!=candidate.LibraryOnly;
        bool newPersonal=mode==ProfileMode.Personal && Store.BindPersonalLibrary(candidate.User!.Id,candidate.LibraryOnly);
        if(switching)Store.SwitchMode(mode,candidate.LibraryOnly);
        var revision=ChangeProfile();
        ClearAudioNote();
        StopFollowingPlaylist();StopDesktop();_api=candidate;
        if(!ReferenceEquals(old,candidate)&&!old.Personal)old.Dispose();
        if(switching||newPersonal){_personalFavorites.Clear();_activeList=null;SetInitialLibrary();UpdateOrder();}
        EndDialog();
        DisplayAccount();
        if(show || mode==ProfileMode.Personal)
        {
            Navigate(Page.Home);
            if(NeedsTidalAccess)Notify(Loc.T("AuthorizeForSearch"));
            else if(show)Notify(mode==ProfileMode.Personal?Loc.T("PersonalTidalRadioConnected"):Loc.T("GoogleProfileConnected"));
        }
        NowPlaying(true);
        ++_signInSeq;
        _signingIn=false;
        if(!Store.PrivateProfile && mode==ProfileMode.Community)
        {
            if(!_isolated)_personal.SetBrokerHeaders(CreateBrokerHeaders);
            RestoreLinkedLibrary();
        }
        try
        {
            await RestoreDesktopSession(autoPlay:false);
            if(!_shutting && revision==_profileRevision)await LoadProfile(revision);
        }
        catch(Exception ex)when(ex is HttpRequestException or HumanError or TaskCanceledException){if(!_shutting)Notify(Friendly.Error(ex));}
    }
    private readonly List<Track> _personalFavorites=[];
    private void Logout()=>Logout(false);
    private void Logout(bool expired)=>Run(async()=>{
        if(_signingIn)return;
        int signInToken=++_signInSeq;
        _signingIn=true;
        try
        {
            ChangeProfile(clearTidalCache:!expired && !Store.IsPersonal && !Store.PrivateProfile);
            ClearAudioNote();
            bool wasPlaying=_link.Connected;
            if(Store.PrivateProfile)
            {
                Store.Prefs.PendingPersonalLogout=true;
                Safe(Store.SavePreferences);
            }
            if(!expired)ForgetDesktopSession();
            StopFollowingPlaylist();StopDesktop();NowPlaying(true);await _link.Reset(Life);
            var wasPersonal=Store.IsPersonal;
            bool failed=false;
            try
            {
                using var expiry=CancellationTokenSource.CreateLinkedTokenSource(Life);expiry.CancelAfter(5000);
                await _api.Logout(expiry.Token);
            }
            catch(Exception ex)when(ex is HttpRequestException or OperationCanceledException or JsonException or HumanError){failed=true;}
            if(!wasPersonal)
            {
                Store.ForgetSession();
                _api.Dispose();
            }
            else
            {
                Store.ClearPersonalActivity();
                if(Store.PrivateProfile && !failed)
                {
                    Store.Prefs.PendingPersonalLogout=false;
                    Safe(Store.SavePreferences);
                }
                _searchTracks=[];_searchBody=null;_searchHeading=null;
                if(!Store.PrivateProfile && !expired && !wasPlaying && !failed)Store.SwitchMode(ProfileMode.Community);
            }
            if(!Store.IsPersonal)_api=new MixerApi(Store.AccountOrigin){SitePlayback=Store.SiteProfile};
            _personalFavorites.Clear();_activeList=null;Welcome.Content=null;SetInitialLibrary();DisplayAccount();UpdateOrder();
            Navigate(Page.Home);NowPlaying(true);
            Notify(expired?Loc.T("SessionExpiredSignInAgain"):failed?(wasPersonal?Loc.T("TidalSignOutUnconfirmed"):Loc.T("LocalSessionRemoved")):Loc.T("SignedOut"));
        }
        finally{if(signInToken==_signInSeq)_signingIn=false;}
    });

    private static Grid Setting(string title,string note,FrameworkElement control)=>
        Setting(title,Paragraph(note,12.5),control);
    private static Grid Setting(string title,TextBlock note,FrameworkElement control)
    {
        var row=GridOf("* auto","auto auto 1");
        var description=V(Paragraph(title,14,"Text",600),note.Spaced(0,3)).Put(row);
        control.VerticalAlignment=VerticalAlignment.Center;control.Put(row,1);
        var padding=control.Margin;
        control.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
        double preferred=control.DesiredSize.Width+238;
        void Fit(double width)
        {
            bool below=width<preferred;
            Grid.SetColumnSpan(description,below?2:1);
            description.Margin=new Thickness(0,13,below?0:20,below?9:13);
            control.Margin=below?new Thickness(0,0,0,14):padding;
            control.HorizontalAlignment=below?HorizontalAlignment.Left:HorizontalAlignment.Right;
            Grid.SetRow(control,below?1:0);
            Grid.SetColumn(control,below?0:1);
            Grid.SetColumnSpan(control,below?2:1);
        }
        row.SizeChanged+=(_,e)=>{if(e.WidthChanged)Fit(e.NewSize.Width);};
        Fit(550);
        Line(1,"Subtle").Put(row,0,2,2);
        return row;
    }
    private static void Section(Panel p,string caption,bool first=false)
    {Text(caption,18.5,"Text",700).Spaced(0,first?0:29,0,6).Put(p);}
    private void SettingsPage()
    {
        _activeList=null;
        _directConnectNote=null;
        var version=typeof(App).Assembly.GetName().Version;
        var g=Screen(Loc.T("Settings"),$"ONDA {version?.ToString(version.Revision>0?4:3)}   ·   Windows x64"+(Store.PrivateProfile?Loc.T("PersonalEdition"):""),LanguagePicker());
        var panel=GridOf("* 44 *","auto auto");panel.Margin=new Thickness(0,0,14,24);
        var left=V().Put(panel);var right=V().Put(panel,2);
        void FitSettings(double width)
        {
            var stack=width<825;
            Grid.SetColumnSpan(left,stack?3:1);
            Grid.SetColumn(right,stack?0:2);
            Grid.SetColumnSpan(right,stack?3:1);
            Grid.SetRow(right,stack?1:0);
            right.Margin=new Thickness(0,stack?24:0,0,0);
        }
        panel.SizeChanged+=(_,e)=>{if(e.WidthChanged)FitSettings(e.NewSize.Width);};
        FitSettings(Body.ActualWidth-24);
        AddLauncherSettings(left);
        if(NeedsTidalAccess)
        {
            Section(left,Loc.T("PersonalTidal"));
            Setting(Loc.T(GameIntegrationEnabled?"SearchAndRadio":"Search"),Loc.T("ConfirmPermissions"),ActionButton(Loc.T("Authorize"),RequestTidalAccess,"arrow-up-right","Text")).Put(left);
        }
        if(!NeedsPlaybackConsent)
        {
            Section(left,Loc.T(GameIntegrationEnabled?"GameAndRadio":"Audio"));
            if(GameIntegrationEnabled)AddGameConnectionSettings(left);
            AddAudioQualitySetting(left);
            if(GameIntegrationEnabled)AddRadioSettings(left);
        }
        Section(right,Loc.T("ProfileAndConnections"),true);
#if RADIO_MIXER_PUBLIC_BUILD
        string currentServer = Store.Prefs.CustomServerUrl is { Length: > 0 } savedServer ? savedServer : Endpoints.Existing;
        Setting(Loc.T("BackendServerUrl"),
            currentServer.Length > 0 ? currentServer : Loc.T("BackendServerUrlHint"),
            ActionButton(Loc.T("Edit"), () => Prompt(Loc.T("BackendServerUrl"), Loc.T("BackendServerUrlHint"), currentServer, Loc.T("Save"), value =>
            {
                string saved = Store.SetCustomServerUrl(value);
                ApplyCustomServerOrigin();
                Notify(Loc.F("BackendServerSaved", saved));
            }, 256), "pencil")).Put(right);
#endif
        Setting(Loc.T("GoogleProfileStreaming"),_api.User?.Name??Loc.T("YoureNotSignedInYet"),ActionButton(_api.SignedIn?Loc.T("Manage"):Loc.T("SignIn"),Account,"user-round")).Put(right);
        if(!Store.PrivateProfile)
        {
            var spotifySettingBtn=SpotifyLinked
                ? ActionButton(Loc.T("Unlink"),DisconnectSpotifyCompanion,"unlink")
                : ActionButton(Loc.T("LinkSpotify"),ConnectSpotifyCompanion,"arrow-up-right");
            if(!SpotifyLinked)ApplyLinkBlock(spotifySettingBtn,SpotifyLinkBlock);
            Setting(Loc.T("SpotifyAccountLibrarySync"),
                SpotifyLinked ? $"{SpotifyDisplayName}  ·  {Loc.T("FavoritesSynced")}  ·  {SpotifySyncStatusLabel}"
                    : SpotifyLinkBlock??Loc.T("LinkSpotifyHint"),
                spotifySettingBtn).Put(right);
            if(SpotifyLinked)
                Setting(Loc.T("LocalSpotifyCache"),
                    Loc.F("CachedFavoritesAndPlaylists",Format.Count(SpotifyFavoritesDisplayCount),_spotifyLibrary.Count.ToString("N0",Loc.Culture)),
                    ActionButton(Loc.T("RebuildCache"),RebuildSpotifyCache,"refresh-cw")).Put(right);
        }
        var tidalSettingBtn=TidalLinked
            ? (_tidal!.UsesV2
                ? ActionButton(Loc.T("Reconnect"),()=>Run(async()=>{await DisconnectTidalForUpgradeAsync();await ConnectTidalCompanion(true);}),"refresh-cw","Text")
                : (NeedsTidalWriteConsent ? ActionButton(Loc.T("EnableSync"),()=>RequestTidalAccess(),"arrow-up-right","Text") : ActionButton(Loc.T("Unlink"),DisconnectTidalCompanion,"unlink")))
            : ActionButton(Loc.T("LinkTidal"),()=>Run(()=>ConnectTidalCompanion(true)),"arrow-up-right");
        if(!TidalLinked)ApplyLinkBlock(tidalSettingBtn,TidalLinkBlock);
        Setting(Loc.T("TidalAccountLibrarySync"),
            TidalLinked ? $"{_tidal!.User!.Name}  ·  {(TidalWritable?Loc.T("FavoritesSynced"):Loc.T("ReadOnlySyncHint"))}  ·  {TidalSyncStatusLabel}"
                : TidalLinkBlock??Loc.T("LinkTidalHint"),
            tidalSettingBtn).Put(right);
        if(TidalLinked)
            Setting(Loc.T("LocalTidalCache"),
                Loc.F("CachedFavoritesAndPlaylists",Format.Count(TidalFavoritesDisplayCount),_tidalLibrary.Count.ToString("N0",Loc.Culture)),
                ActionButton(Loc.T("RebuildCache"),RebuildTidalCache,"refresh-cw")).Put(right);
        if(GameIntegrationEnabled && !NeedsPlaybackConsent)Setting(Loc.T("InGameRadio"),
            _link.Connected
                ? (_link.Notice.Length>0?_link.Notice:Loc.T("PluginConnectedOnThisPc"))
                : (_link.Notice.Length>0?_link.Notice:Loc.T("WaitingForTheRadioMixerPlugin")),
            Icon(_link.Connected?"radio":"radio-tower",22,_link.Connected?"Signal":"Muted")).Put(right);
        if(GameIntegrationEnabled && !Store.IsPersonal)
        {
            bool secured=_api.CanAuthorizeRadio;
            Setting(Loc.T("RadioMixerConnection"),secured?(Store.SiteProfile?Loc.T("GameConnectionDescription"):Loc.T("ProtectedServiceWithShortPlaybackSessions")):Loc.T("RadioAuthDescription"),
                secured?Icon("shield-check",21,"Signal"):ActionButton(Loc.T("Check"),TryGateway,"shield-check")).Put(right);
        }
        Section(right,Loc.T("Shortcuts"));
        foreach(var (key,caption) in new[]{(Loc.T("CtrlK"),Loc.T("Search")),(Loc.T("FilterKeys"),Loc.T("FilterPlaylist")),(Loc.T("SpaceKey"),Loc.T("PlayOrPause")),("←  /  →",Loc.T("Volume")),(Loc.T("PreviousNextKeys"),Loc.T("PreviousOrNext")),(Loc.T("CtrlL"),Loc.T("Library")),(Loc.T("CtrlM"),Loc.T("MiniPlayer")),("Esc",Loc.T("Back"))})
        {
            var k=GridOf("* auto").Spaced(0,7).Put(right);
            Text(caption,13,"Muted",500).Put(k);Text(key,12.5,"Text",550).Put(k,1);
        }
        Scroll(panel).Put(g,0,1);
    }

    private void AddGameConnectionSettings(Panel left)
    {
        bool modOk=Store.IsVodkaInstalled(out var modDir);
        string? activePortalExe=modOk ? Workspace.TryFindPortalExecutable(modDir) : null;
        string activeModLabel=modOk
            ? (activePortalExe!=null ? $"{Workspace.PortalDisplayName(activePortalExe)}  ·  {modDir}" : modDir)
            : "";
        var modControl=new WrapPanel{Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
        if(modOk)
        {
            ActionButton(Loc.T("AutoDetect"),()=>Safe(AutoDetectPortalAndInstall),"radar").Spaced(0,3,8,3).Put(modControl);
            ActionButton(Loc.T("Change"),()=>Safe(()=>PickVodkaAndInstall()),"folder-open").Spaced(0,3,8,3).Put(modControl);
            ActionButton("DLL",()=>Safe(Store.OpenPluginFolder),"arrow-up-right").Spaced(0,3,8,3).Put(modControl);
            ActionButton(Loc.T("Remove"),ConfirmUninstallVodka,"trash-2").Spaced(0,3,0,3).Put(modControl);
        }
        else
        {
            ActionButton(Loc.T("AutoDetect"),()=>Safe(AutoDetectPortalAndInstall),"radar","Text").Spaced(0,3,8,3).Put(modControl);
            ActionButton(Loc.T("Install"),()=>Safe(()=>PickVodkaAndInstall()),"download").Spaced(0,3,8,3).Put(modControl);
            ActionButton(Loc.T("DllFolder"),()=>Safe(Store.OpenPluginFolder),"folder-open").Spaced(0,3,0,3).Put(modControl);
        }
        Setting(Loc.T("GamePlugin"),
            modOk
                ? Loc.F("PluginActiveAt",activeModLabel)
                : Loc.T("GamePluginInstructions"),
            modControl).Put(left);
        bool envWarn=!_isolated && GameConnector.CheckEnvironment(Store).Count>0;
        _directConnectNote=Paragraph(DirectConnectDescription(),12.5,envWarn?"#F6CBBF":"Muted");
        var connectNowBtn=ActionButton(Loc.T("ConnectNow"),()=>Run(()=>AttachToGameAsync(false)),"link-2",_gameDetected && !_link.Connected ? "Text" : "Input");
        connectNowBtn.IsEnabled=!_attachingGame && !_link.Connected;
        var waitBtn=_waitingForGame
            ? ActionButton(Loc.T("CancelWait"),()=>CancelWaitForGame(true),"x")
            : ActionButton(Loc.T("WaitForGameAction"),ToggleWaitForGame,"clock");
        waitBtn.IsEnabled=_waitingForGame || (!_attachingGame && !_link.Connected);
        Setting(Loc.T("DirectConnectTitle"),_directConnectNote,H(connectNowBtn,waitBtn.Spaced(8))).Put(left);
        Setting(Loc.T("MainStationName"),Store.MainStation,ActionButton(Loc.T("Edit"),()=>Prompt(Loc.T("StationName"),Loc.T("NameShownOnTheRadioWheel"),Store.MainStation,Loc.T("Save"),value=>{
            Store.SaveConfig(c=>c["station_name"]=value);SettingsPage();ShowStations();Notify(Loc.T("NameSavedForTheNextLaunch"));
        },42),"pencil")).Put(left);
    }

    private void AddAudioQualitySetting(Panel left)
    {
        var quality=Store.Get("preferred_quality","HI_RES_LOSSLESS");
        string Label(string q)=>q switch {"HI_RES_LOSSLESS"=>"Hi-Res Lossless","LOSSLESS"=>"Lossless","HIGH"=>Loc.T("HighQuality"),"LOW"=>Loc.T("StandardQuality"),_=>Loc.T("Automatic")};
        var qButton=ActionButton(Label(quality),()=>{},"chevron-down");
        qButton.Click+=(_,_)=>Menu(qButton,new[]{"HI_RES_LOSSLESS","LOSSLESS","HIGH","LOW"}.Select(q=>(q==quality?"check":"music",Label(q),(Action)(()=>Safe(()=>{
            Store.SaveConfig(c=>c["preferred_quality"]=q);SettingsPage();
            Notify(Loc.T(GameIntegrationEnabled?"QualitySaved":"MusicQualitySaved"));
        })))).ToArray());
        Setting(Loc.T("AudioQuality"),
            Loc.T(GameIntegrationEnabled?"QualityDescription":"MusicQualityDescription"),qButton).Put(left);
    }

    private void AddRadioSettings(Panel left)
    {
        var flags=new[]{("dynamic_chaining",Loc.T("DynamicMix"),Loc.T("DynamicMixDescription")),("hide_vanilla_stations",Loc.T("MyStationsOnly"),Loc.T("HideOtherStations")),("interior_ambient_radio",Loc.T("IndoorRadio"),Loc.T("IndoorRadioHint")),("club_ambient_radio",Loc.T("ClubRadio"),Loc.T("ClubRadioHint"))};
        foreach(var (key,title,note) in flags)
        {
            var toggle=Toggle(Store.Get(key,true),v=>Safe(()=>{Store.SaveConfig(c=>c[key]=v);Notify(Loc.T("SettingSavedForTheNextLaunch"));}),title);
            Setting(title,note,toggle).Put(left);
        }
    }

    private void AddLauncherSettings(Panel launcher)
    {
        Section(launcher,Loc.T("Launcher"),true);
        Setting(Loc.T("UsageMode"),Loc.T("UsageModeHint"),UsageModePicker()).Put(launcher);
        Setting(Loc.T("DiscordPresenceTitle"),Loc.T("DiscordPresenceDescription"),
            Toggle(Store.Prefs.DiscordPresence,value=>{
                Store.Prefs.DiscordPresence=value;
                UpdateDiscordPresence();
                SaveSoon();
            },Loc.T("DiscordPresenceTitle"))).Put(launcher);
        Setting(Loc.T("ReducedMotion"),Loc.T("ReduceTransitionsBetweenPages"),Toggle(Store.Prefs.CompactAnimations,value=>{Store.Prefs.CompactAnimations=value;SaveSoon();},Loc.T("ReduceMotion"))).Put(launcher);
        if(Store.PrivateProfile)
            Setting(Loc.T("PrivateProfile"),Loc.T("LocalSessionDescription"),Icon("lock-keyhole",19,"Muted")).Put(launcher);
        else
        {
            var automatic=Toggle(Store.Prefs.AutoUpdate,value=>{Store.Prefs.AutoUpdate=value;SaveSoon();},Loc.T("AutomaticUpdates"));
            Setting(Loc.T("AutomaticUpdates"),Loc.T("AutoUpdateDescription"),automatic).Put(launcher);
            var bar=GridOf("* auto").Spaced(0,18).Put(launcher);
            _updateLabel=Paragraph(_progressText??(_update==null?null:Loc.Message(_update.Message))??(LauncherUpdater.IsConfigured?Loc.T("CheckTheLauncherVersion"):Loc.T("TheUpdateChannelIsNotConfigured")),12.8).Spaced(0,0,16).Put(bar);
            var button=ActionButton(_update?.State==UpdateState.Ready?Loc.T("Restart"):_update?.State==UpdateState.Available?Loc.T("Download"):Loc.T("CheckNow"),()=>Run(()=>CheckUpdates(false)),_update?.State==UpdateState.Ready?"rotate-cw":"refresh-cw");
            button.IsEnabled=!_checking&&LauncherUpdater.IsConfigured;button.Put(bar,1);
        }
    }
    private void TryGateway()=>Run(async()=>{
        if(_link.Connected){Notify(Loc.T("CloseGameBeforeSwitchingServices"));return;}
        string protectedOrigin=Endpoints.Protected;
        if(string.IsNullOrEmpty(protectedOrigin)){Notify(Loc.T("ConfigureBackendServerFirst"));return;}
        using var candidate=new MixerApi(protectedOrigin);
        JsonElement config;
        try {config=await candidate.Call("/launcher/config",Life);}
        catch (Exception ex) when(ex is HttpRequestException or JsonException)
        {Notify(Loc.T("ProtectedServiceDisabled"));return;}
        if(!config.Yes("googleEnabled")||!config.Yes("playbackEnabled")||!config.Yes("catalogEnabled")||config.Num("protocol")!=1)
        {Notify(Loc.T("ProtectedServiceNotReady"));return;}
        if(config.Yes("sitePlayback") && _api.Origin==Endpoints.Existing)
        {
            Confirm(Loc.T("EnableProtectedRadio"),Loc.T("PluginUsesSiteNextLaunch"),Loc.T("Enable"),()=>{
                if(_link.Connected||Store.IsPersonal||_api.Origin!=Endpoints.Existing)return;
                Store.SaveConfig(c=>c["launcher_profile"]="site",endpoint:Endpoints.Protected);
                _api.SitePlayback=true;Store.SavePreferences();DisplayAccount();SettingsPage();
                if(_api.SignedIn)Notify(Loc.T("ProtectedRadioEnabled"));
                else LoginGoogle();
            });
            return;
        }
        Confirm(Loc.T("EnableProtectedConnection"),Loc.T("PluginUsesNewServiceNextLaunch"),Loc.T("Enable"),()=>{
            if(_link.Connected||Store.IsPersonal)return;
            Store.SaveConfig(c=>c.Remove("launcher_profile"),endpoint:Endpoints.Protected);Store.SavePreferences();
            ChangeProfile();StopDesktop();_api.Dispose();_api=new MixerApi(Endpoints.Protected);_library=[];
            DisplayAccount();SettingsPage();LoginGoogle();
        });
    });
    private async Task CheckUpdates(bool auto, bool forceDownload = false)
    {
        if(Store.PrivateProfile || _checking || !LauncherUpdater.IsConfigured)return;
        if(_update?.State==UpdateState.Ready && !auto)
        {
            if(_link.Connected){Notify(Loc.T("CloseTheGameBeforeUpdating"));return;}
            if(await LauncherUpdater.StartInstallAsync())Application.Current.Shutdown();
            else Notify(Loc.Message(LauncherUpdater.LastInstallError));
            return;
        }
        _checking=true;_progressText=Loc.T("CheckingUpdates");
        if(_page==Page.Settings&&_updateLabel!=null)_updateLabel.Text=_progressText;
        try
        {
            bool install=_update?.State==UpdateState.Available;
            _update=await LauncherUpdater.CheckAsync(Life);
            if(_update.State==UpdateState.Available && (auto&&Store.Prefs.AutoUpdate||install||forceDownload))
            {
                var progress=new Progress<double>(p=>{_progressText=Loc.F("UpdateProgress",p);if(_page==Page.Settings&&_updateLabel!=null)_updateLabel.Text=_progressText;});
                _update=await LauncherUpdater.DownloadAsync(progress,Life);
            }
            if(auto&&_update.State==UpdateState.Ready)
            {Notify(Loc.T("UpdateReadyRestartFromSettingsToInstall"));_settings.Content=Icon("circle-arrow-up",20,"Signal");}
        }
        finally{_checking=false;_progressText=null;if(_page==Page.Settings&&!_shutting)SettingsPage();}
    }
}

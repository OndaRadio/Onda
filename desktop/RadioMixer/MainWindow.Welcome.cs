using System.Windows.Automation;
using static RadioMixer.UI.Kit;
using Page=RadioMixer.Models.Page;

namespace RadioMixer;

public partial class MainWindow
{
    private void UpdateWelcome()
    {
        bool welcome=!LocalOnly && _page==Page.Home && Store.RequiresProfile && !_api.SignedIn && !_restoringProfile && !Store.InvalidConfig;
        if(Store.PrivateProfile)AccountBtn.Visibility=welcome?Visibility.Collapsed:Visibility.Visible;
        HomeView.Visibility=_page==Page.Home && !welcome?Visibility.Visible:Visibility.Collapsed;
        Welcome.Visibility=welcome?Visibility.Visible:Visibility.Collapsed;
        if(!welcome || Welcome.Content!=null)return;
        var heading=Text(Store.PrivateProfile?Loc.T("YourTidalRadio"):Loc.T("SignInToRadioMixer"),30,"Text",780);
        heading.TextWrapping=TextWrapping.Wrap;
        heading.TextTrimming=TextTrimming.None;
        var choices=AccountChoices(welcome:true);
#if RADIO_MIXER_PUBLIC_BUILD
        var form=V(heading.Spaced(0,0,0,9),BuildPublicBackendConfigCard().Spaced(0,4,0,14),choices).Spaced(8,4,8,4);
#else
        var form=V(heading.Spaced(0,0,0,9),choices).Spaced(8,4,8,4);
#endif
        var viewport=Scroll(form);
        viewport.Focusable=false;
        viewport.VerticalAlignment=VerticalAlignment.Center;
        viewport.MaxWidth=556;
        AutomationProperties.SetLabeledBy(viewport,heading);
        Welcome.Content=viewport;
    }

#if RADIO_MIXER_PUBLIC_BUILD
    private Border BuildPublicBackendConfigCard()
    {
        string initial = Store.Prefs.CustomServerUrl is { Length: > 0 } saved ? saved : Endpoints.Existing;
        var input = new TextBox
        {
            Text = initial,
            MaxLength = 256,
            FontSize = 13,
            Padding = new Thickness(10, 7, 10, 7)
        };
        AutomationProperties.SetAutomationId(input, "CustomServerUrlBox");
        AutomationProperties.SetName(input, Loc.T("BackendServerUrl"));

        var placeholder = Text("https://your-backend.example.com", 13, "#7A7B82");
        placeholder.Margin = new Thickness(12, 0, 10, 0);
        placeholder.IsHitTestVisible = false;
        placeholder.Visibility = initial.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        input.TextChanged += (_, _) =>
            placeholder.Visibility = string.IsNullOrEmpty(input.Text) ? Visibility.Visible : Visibility.Collapsed;

        void SaveUrl()
        {
            Safe(() =>
            {
                string savedUrl = Store.SetCustomServerUrl(input.Text);
                ApplyCustomServerOrigin();
                Notify(Loc.F("BackendServerSaved", savedUrl));
            });
        }

        input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                SaveUrl();
            }
        };

        var inputHost = new Grid();
        inputHost.Children.Add(input);
        inputHost.Children.Add(placeholder);

        var row = GridOf("* 8 auto");
        inputHost.Put(row, 0);
        var saveBtn = ActionButton(Loc.T("Save"), SaveUrl, "check", "Input", 36);
        AutomationProperties.SetAutomationId(saveBtn, "SaveCustomServerUrl");
        saveBtn.Put(row, 2);

        var body = V(
            Text(Loc.T("BackendServerUrl"), 13.5, "Text", 650),
            Paragraph(Loc.T("BackendServerUrlHint"), 12, "Muted").Spaced(0, 3, 0, 9),
            row);
        var card = Card(body, 8, "#16171A", 12);
        card.BorderBrush = BrushFor("#2B2C31");
        card.BorderThickness = new Thickness(1);
        return card;
    }
#endif

    private FrameworkElement AccountFooter(bool welcome)
    {
        var footer=GridOf("14 * auto").Spaced(0,welcome?8:18);
        Icon("lock-keyhole",14,"Muted").Put(footer);
        Paragraph(Loc.T("AccountPrivacyNote"),12,"Muted").Spaced(8,0,10).Put(footer,1)
            .VerticalAlignment=VerticalAlignment.Center;
        if(welcome)LanguagePicker(compact:true).Put(footer,2);
        return footer;
    }

    private Button WelcomeProfile(SignInProvider provider,FrameworkElement mark,string heading,string detail,string action,Action callback,bool disabled)
    {
        var row=GridOf("*","auto auto");
        if(provider!=SignInProvider.Google)row.RowDefinitions[1].SharedSizeGroup="LibraryAccount";
        Line(1,"Subtle").Put(row);
        var content=GridOf("42 * 26").Spaced(0,13,3,13).Put(row,0,1);
        mark.HorizontalAlignment=HorizontalAlignment.Center;
        mark.VerticalAlignment=VerticalAlignment.Center;
        mark.Spaced(0,0,10,0).Put(content);
        var title=Text(heading,16,"Text",680);
        title.TextWrapping=TextWrapping.Wrap;
        var description=Paragraph(detail,13,disabled?"Text":"Muted");
        description.LineHeight=18;
        V(title,description.Spaced(0,3)).Spaced(0,0,14).Put(content,1).VerticalAlignment=VerticalAlignment.Center;
        Icon(disabled?"lock-keyhole":"arrow-up-right",18,disabled?"Text":"Muted").Put(content,2);

        var button=ButtonOf(row,disabled?null:callback,action);
        button.HorizontalContentAlignment=HorizontalAlignment.Stretch;
        button.Padding=new Thickness(0);
        if(disabled)ApplyLinkBlock(button,detail);
        AutomationProperties.SetAutomationId(button,provider+"SignIn");
        AutomationProperties.SetHelpText(button,description.Text);
        if(provider==SignInProvider.Tidal && !disabled)button.Loaded+=(_,_)=>Run(async()=>{
            await ShowTidalAvailability(title,description);
            button.Tip(title.Text==heading?action:title.Text);
            AutomationProperties.SetHelpText(button,description.Text);
        },true);
        return button;
    }
}

using System.Windows;
using System.Windows.Controls;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private void CardDavOptions_Click(object sender,RoutedEventArgs e)
    {
        if(_shutdownStarted)return;
        try
        {
            var dialog=new CardDavOptionsWindow(CardDavSettings.LoadConfigured()){Owner=this};
            if(dialog.ShowDialog()==true){CardDavSourceCache.Invalidate();ResetCardDavSchedule();_contactPanel=null;_personViewLoad?.Cancel();_=RefreshPersonViewAsync();}
        }
        catch(Exception ex)
        {
            // Do not write credentials or server response bodies to logs.
            PcasaDialog.Show(this,UiLanguage.T("CardDAV-Einstellungen konnten nicht geöffnet werden."),
                "CardDAV",MessageBoxButton.OK,MessageBoxImage.Error);
            PCasaDiagnostics.Write("CardDAV.Options",new InvalidOperationException(ex.GetType().Name));
        }
    }
}

internal sealed class CardDavOptionsWindow : Window
{
    private readonly TextBox _url=new();
    private readonly TextBox _user=new();
    private readonly PasswordBox _password=new();
    private readonly ComboBox _books=new(){DisplayMemberPath="Name",MaxDropDownHeight=280};
    private readonly ComboBox _interval=new(){DisplayMemberPath="Label",SelectedValuePath="Minutes"};
    private sealed record Interval(int Minutes,string Label);
    private readonly Button _test=new(){MinWidth=120};
    private readonly TextBlock _result=new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,8)};
    private readonly Button _ok=new(){MinWidth=85,IsDefault=true};
    private readonly Button _remove=new(){MinWidth=100};
    private readonly CheckBox _enabled=new(){Margin=new Thickness(0,0,0,10)};
    private CancellationTokenSource? _request;
    private bool _tested,_closed,_initializing=true,_removeRequested;
    private readonly CardDavSettings? _previous;

    public CardDavOptionsWindow(CardDavSettings? previous)
    {
        _previous=previous;
        Title="CardDAV";Width=530;SizeToContent=SizeToContent.Height;
        ResizeMode=ResizeMode.NoResize;WindowStartupLocation=WindowStartupLocation.CenterOwner;
        ShowInTaskbar=false;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var root=new StackPanel{Margin=new Thickness(14)};Content=root;
        _enabled.Content=UiLanguage.T("CardDAV aktiviert");_enabled.IsChecked=previous?.Enabled==true;
        root.Children.Add(_enabled);
        void Field(string label,Control input)
        {
            root.Children.Add(new TextBlock{Text=UiLanguage.T(label),Margin=new Thickness(0,0,0,3)});
            input.Margin=new Thickness(0,0,0,10);root.Children.Add(input);
        }
        Field("CardDAV-URL",_url);Field("Benutzername",_user);Field("Passwort",_password);
        _test.Content=UiLanguage.T("Verbindung testen");
        _test.HorizontalAlignment=HorizontalAlignment.Right;_test.Margin=new Thickness(0,0,0,10);
        root.Children.Add(_test);root.Children.Add(_result);
        Field("Adressbuch",_books);
        _interval.ItemsSource=new[]{0,1,5,10,15,30,60,120}.Select(i=>new Interval(i,i==0?UiLanguage.T("Deaktiviert"):UiLanguage.Format("{0} Minuten",i))).ToArray();
        _interval.SelectedValue=previous?.SyncMinutes??15;
        Field("Synchronisationsintervall",_interval);
        var actions=new DockPanel{Margin=new Thickness(0,4,0,0)};
        _remove.Content=UiLanguage.T("Entfernen");
        DockPanel.SetDock(_remove,Dock.Left);actions.Children.Add(_remove);
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        buttons.Children.Add(new Button{Content=UiLanguage.T("Abbrechen"),IsCancel=true,MinWidth=85,Margin=new Thickness(0,0,6,0)});
        _ok.Content=UiLanguage.T("OK");buttons.Children.Add(_ok);actions.Children.Add(buttons);root.Children.Add(actions);
        if(previous is not null)
        {
            _url.Text=previous.Endpoint;_user.Text=previous.UserName;
            try
            {
                _password.Password=previous.ReadPassword();
                _books.ItemsSource=new[]{new CardDavClient.AddressBook(previous.BookUri,previous.AddressBookName)};
                _books.SelectedIndex=0;
                _tested=true;
            }
            catch
            {
                // A restored profile under a different Windows account
                // requires the password to be re-entered and tested.
                _tested=false;
            }
        }
        _initializing=false;
        _url.TextChanged+=(_,_)=>InvalidateTest();
        _user.TextChanged+=(_,_)=>InvalidateTest();
        _password.PasswordChanged+=(_,_)=>InvalidateTest();
        _books.SelectionChanged+=(_,_)=>Sync();
        _enabled.Checked+=(_,_)=>{_removeRequested=false;Sync();};
        _enabled.Unchecked+=(_,_)=>Sync();
        _test.Click+=async (_,_)=>await TestAsync();
        _remove.Click+=(_,_)=>{
            _removeRequested=true;
            _enabled.IsChecked=false;
            _url.Clear();_user.Clear();_password.Clear();
            Sync();
        };
        _ok.Click+=(_,_)=>Save();
        Closed+=(_,_)=>{_closed=true;if(_request is { } pending)_=pending.CancelAsync();_password.Clear();};
        Sync();
    }

    private void InvalidateTest()
    {
        if(_initializing||_closed)return;
        _tested=false;_books.ItemsSource=null;_result.Text="";Sync();
    }

    private void Sync()
    {
        if(_closed)return;
        bool active=_enabled.IsChecked==true,busy=_request is not null;
        _enabled.IsEnabled=!busy;
        _url.IsEnabled=_user.IsEnabled=_password.IsEnabled=active&&!busy;
        _test.IsEnabled=active&&!busy&&_url.Text.Trim().Length>0&&_user.Text.Trim().Length>0&&_password.Password.Length>0;
        _books.IsEnabled=active&&!busy&&_tested;_interval.IsEnabled=active&&!busy;
        _remove.IsEnabled=!busy;
        _ok.IsEnabled=!busy&&(!active||(_tested&&_books.SelectedItem is CardDavClient.AddressBook));
    }

    private async Task TestAsync()
    {
        if(_request is not null||_closed)return;
        var oldBook=(_books.SelectedItem as CardDavClient.AddressBook)?.Uri;
        _tested=false;_books.ItemsSource=null;
        using var request=new CancellationTokenSource(CardDavClient.ConnectionTestTimeout);
        var token=request.Token;
        _request=request;_result.Text=UiLanguage.T("Verbindung wird geprüft …");Sync();
        try
        {
            var endpoint=CardDavSettings.ValidateUri(_url.Text);
            var user=_user.Text.Trim();var password=_password.Password;
            // Do not run DNS, HTTP or XML parsing on Dispatcher.
            var result=await Task.Run(async ()=>
            {
                using var client=new CardDavClient(endpoint,user,password,
                    diagnostics:message=>PCasaDiagnostics.WriteMessage("CardDAV.Transport",message));
                return await client.TestConnectionAsync(oldBook,token).ConfigureAwait(false);
            },token).WaitAsync(token);
            var books=result.Books;
            if(_closed)return;
            request.Token.ThrowIfCancellationRequested();
            if(books.Count==0)
            {
                _result.Text=UiLanguage.T("Keine CardDAV-Adressbücher gefunden.");
                return;
            }
            _result.Text=string.Format(UiLanguage.T("Verbindung erfolgreich: {0} Adressbücher, {1} Kontakte im geprüften Adressbuch."),books.Count,result.ResourceCount);
            _books.ItemsSource=books;
            _books.SelectedItem=books.FirstOrDefault(b=>b.Uri==oldBook);
            if(_books.SelectedIndex<0&&books.Count==1)_books.SelectedIndex=0;
            _tested=true;
        }
        catch(OperationCanceledException)
        {
            if(!_closed)_result.Text=UiLanguage.T("Zeitüberschreitung.");
        }
        catch(Exception ex)
        {
            if(!_closed)_result.Text=UiLanguage.T("CardDAV-Verbindung fehlgeschlagen.")+" "+CardDavSourceCache.ErrorText(ex);
        }
        finally{_request=null;Sync();}
    }

    private void Save()
    {
        if(!_ok.IsEnabled||_closed)return;
        try
        {
            if(_enabled.IsChecked!=true)
            {
                if(_removeRequested)CardDavSettings.Remove();
                else if(_previous is not null)(_previous with {Enabled=false}).Save();
            }
            else if(_books.SelectedItem is CardDavClient.AddressBook book)
                (CardDavSettings.Create(_url.Text,_user.Text,_password.Password,book) with {SyncMinutes=(int)(_interval.SelectedValue??15)}).Save();
            else return;
            DialogResult=true;
        }
        catch(Exception)
        {
            PcasaDialog.Show(this,UiLanguage.T("CardDAV-Einstellungen konnten nicht gespeichert werden."),
                "CardDAV",MessageBoxButton.OK,MessageBoxImage.Error);
        }
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using PCasa.App.Services;

namespace PCasa.App;

/// <summary>
/// One themed owner for ordinary PCasa confirmations, warnings and errors.
/// This replaces native Windows MessageBox chrome without changing the
/// confirmation semantics of existing callers.
/// </summary>
public static class PcasaDialog
{
    public static MessageBoxResult Show(string message, string caption,
        MessageBoxButton buttons, MessageBoxImage icon,
        MessageBoxResult defaultResult = MessageBoxResult.None)
        => Show(null, message, caption, buttons, icon, defaultResult);

    public static MessageBoxResult Show(Window? owner, string message,
        string caption, MessageBoxButton buttons, MessageBoxImage icon,
        MessageBoxResult defaultResult = MessageBoxResult.None,
        IReadOnlyDictionary<MessageBoxResult, string>? captions = null)
        => ShowCore(owner,message,caption,buttons,icon,defaultResult,captions,false);

    // A one-use authorization for precisely the immutable job shown to the user.
    // The durable journal is the receipt after admission; recovery does not
    // display another dialog or create a new authorization for the same job.
    internal sealed class ConfirmedDeletion
    {
        private readonly string _key,_type,_payload;
        private int _consumed;
        private ConfirmedDeletion(string key,string type,string payload)
            => (_key,_type,_payload)=(key,type,payload);

        internal static bool RequiresConfirmation(string type)
            => type is "gallery-delete-v1" or "folder-filesystem-delete-v1";

        internal static ConfirmedDeletion? Request(Window owner,string key,string type,
            string payload,string message,string caption,string trigger)
        {
            if(!RequiresConfirmation(type))throw new ArgumentException("Not a deletion recipe.",nameof(type));
            PCasaDiagnostics.WriteMessage("Deletion.Request",$"Key={key}; Type={type}; Trigger={trigger}");
            if(!owner.Dispatcher.CheckAccess()||System.Windows.Interop.ComponentDispatcher.IsThreadModal)
            {
                PCasaDiagnostics.WriteMessage("Deletion.Confirmation",$"Key={key}; Result=BlockedModalOrThread");
                return null;
            }
            var result=ShowCore(owner,message,caption,MessageBoxButton.YesNo,MessageBoxImage.Warning,
                MessageBoxResult.No,new Dictionary<MessageBoxResult,string>{
                    [MessageBoxResult.Yes]=UiLanguage.T("Löschen"),
                    [MessageBoxResult.No]=UiLanguage.T("Abbrechen")},true);
            PCasaDiagnostics.WriteMessage("Deletion.Confirmation",$"Key={key}; Result={result}");
            return result==MessageBoxResult.Yes?new ConfirmedDeletion(key,type,payload):null;
        }

        internal bool Consume(string key,string type,string payload)
            => _key==key&&_type==type&&_payload==payload&&
                System.Threading.Interlocked.Exchange(ref _consumed,1)==0;
    }

    private static MessageBoxResult ShowCore(Window? owner,string message,string caption,
        MessageBoxButton buttons,MessageBoxImage icon,MessageBoxResult defaultResult,
        IReadOnlyDictionary<MessageBoxResult,string>? captions,bool explicitDeletion)
    {
        var app = Application.Current;
        if (app is null)
            return explicitDeletion?MessageBoxResult.No:
                MessageBox.Show(owner, message, caption, buttons, icon, defaultResult);
        if (!app.Dispatcher.CheckAccess())
            return app.Dispatcher.Invoke(() =>
                ShowCore(owner, message, caption, buttons, icon, defaultResult, captions,explicitDeletion));

        owner ??= app.Windows.OfType<Window>()
            .FirstOrDefault(w => w.IsActive && w.IsVisible)
            ?? (app.MainWindow is { IsVisible: true } main ? main : null);

        var safeDefault = defaultResult == MessageBoxResult.None
            ? buttons switch
            {
                MessageBoxButton.YesNo or MessageBoxButton.YesNoCancel
                    => MessageBoxResult.No,
                MessageBoxButton.OKCancel => MessageBoxResult.Cancel,
                _ => MessageBoxResult.OK
            }
            : defaultResult;
        var answer = MessageBoxResult.None;
        var dialog = new Window
        {
            Title = string.IsNullOrWhiteSpace(caption) ? "PCasa" : caption,
            Width = 510,
            SizeToContent = SizeToContent.Height,
            MinWidth = 400,
            MaxHeight = Math.Max(240, SystemParameters.WorkArea.Height - 70),
            WindowStartupLocation = owner is not null
                ? WindowStartupLocation.CenterOwner
                : WindowStartupLocation.CenterScreen,
            ResizeMode = ResizeMode.CanResize,
            ShowInTaskbar = owner is null,
            Owner = owner
        };
        dialog.SetResourceReference(Control.BackgroundProperty, "PcasaPanelBrush");
        dialog.SetResourceReference(Control.ForegroundProperty, "PcasaTextBrush");

        var grid = new Grid { Margin = new Thickness(18, 15, 18, 15) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        dialog.Content = grid;

        var heading = new TextBlock
        {
            Text = dialog.Title,
            FontWeight = FontWeights.SemiBold,
            FontSize = 19,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 0, 0, 14)
        };
        grid.Children.Add(heading);

        var body = new DockPanel { LastChildFill = true };
        Grid.SetRow(body, 1);
        grid.Children.Add(body);
        var kind = icon switch
        {
            MessageBoxImage.Warning => "!",
            MessageBoxImage.Error => "×",
            MessageBoxImage.Question => "?",
            _ => "i"
        };
        var symbol = new TextBlock
        {
            Text = kind,
            Width = 40,
            Height = 40,
            TextAlignment = TextAlignment.Center,
            FontWeight = FontWeights.SemiBold,
            FontSize = 25,
            Margin = new Thickness(0, 1, 14, 0),
            VerticalAlignment = VerticalAlignment.Top
        };
        symbol.SetResourceReference(TextBlock.ForegroundProperty, "PcasaTextBrush");
        DockPanel.SetDock(symbol, Dock.Left);
        body.Children.Add(symbol);
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = Math.Max(90, SystemParameters.WorkArea.Height - 235)
        };
        body.Children.Add(scroll);
        scroll.Content = new TextBox
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            IsReadOnly = true,
            IsReadOnlyCaretVisible = false,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(0),
            FontSize = 13,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false
        };

        var buttonsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 13, 0, 0)
        };
        Grid.SetRow(buttonsPanel, 2);
        grid.Children.Add(buttonsPanel);
        var choices = buttons switch
        {
            MessageBoxButton.YesNo => new[] { MessageBoxResult.Yes, MessageBoxResult.No },
            MessageBoxButton.YesNoCancel => new[] { MessageBoxResult.Yes, MessageBoxResult.No, MessageBoxResult.Cancel },
            MessageBoxButton.OKCancel => new[] { MessageBoxResult.OK, MessageBoxResult.Cancel },
            _ => new[] { MessageBoxResult.OK }
        };
        Button? defaultButton=null;
        foreach (var choice in choices)
        {
            var button = new Button
            {
                Content = captions is not null && captions.TryGetValue(choice, out var custom)
                    ? custom : UiLanguage.T(choice switch
                {
                    MessageBoxResult.Yes => "Ja",
                    MessageBoxResult.No => "Nein",
                    MessageBoxResult.Cancel => "Abbrechen",
                    _ => "OK"
                }),
                MinWidth = 95,
                Height = 32,
                Margin = new Thickness(8, 0, 0, 0),
                IsDefault = choice == safeDefault,
                IsCancel = choice == MessageBoxResult.Cancel ||
                    (choice == MessageBoxResult.No &&
                     buttons == MessageBoxButton.YesNo)
            };
            if (app.TryFindResource("PcasaStatusButtonStyle") is Style style)
                button.Style = style;
            // No routed Click alone (default Return, repeated input or a
            // stale click) can approve an irreversible deletion. A fresh
            // gesture on the affirmative button is required; Cancel remains
            // the normal Return/Escape target until deliberately focusing Yes.
            bool affirmative=explicitDeletion&&choice==MessageBoxResult.Yes;
            bool armed=false;
            if(affirmative)
            {
                button.PreviewMouseLeftButtonDown+=(_,e)=>{armed=e.ClickCount==1;};
                button.PreviewKeyDown+=(_,e)=>
                {
                    if(e.Key is not (Key.Enter or Key.Space))return;
                    armed=button.IsKeyboardFocusWithin&&!e.IsRepeat;
                    if(!armed)e.Handled=true;
                };
                button.IsKeyboardFocusWithinChanged+=(_,e)=>{if(e.NewValue is false)armed=false;};
                dialog.Deactivated+=(_,_)=>armed=false;
            }
            button.Click += (_, _) =>
            {
                if(affirmative&&!armed)return;
                armed=false;
                answer = choice;
                dialog.Close();
            };
            buttonsPanel.Children.Add(button);
            if(button.IsDefault)defaultButton=button;
        }
        // The confirmation's explicit safe default also owns initial focus.
        dialog.Loaded+=(_,_)=>defaultButton?.Focus();
        dialog.Closed += (_, _) =>
        {
            if (answer == MessageBoxResult.None)
                answer = buttons == MessageBoxButton.OK ? MessageBoxResult.OK :
                    buttons == MessageBoxButton.YesNo ? MessageBoxResult.No :
                    MessageBoxResult.Cancel;
        };
        dialog.ShowDialog();
        return answer == MessageBoxResult.None ? safeDefault : answer;
    }
}

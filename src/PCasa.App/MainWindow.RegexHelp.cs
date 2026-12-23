using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    // Only the inline Info button opens this modeless reference. Keep one
    // owned window so the editor remains usable and repeated clicks cannot
    // create overlapping help instances.
    private Window? _regexHelpWindow;

    private void HelpRegex_Click(object sender,RoutedEventArgs e)
    {
        if (_regexHelpWindow is { } existing)
        {
            if (existing.WindowState==WindowState.Minimized)
                existing.WindowState=WindowState.Normal;
            return;
        }
        const string title="Reguläre Ausdrücke – Hilfe und Beispiele";
        var dialog=new Window{Owner=this,Title=UiLanguage.T(title),Width=810,Height=690,
            MaxWidth=SystemParameters.WorkArea.Width,MaxHeight=SystemParameters.WorkArea.Height,
            MinWidth=480,MinHeight=300,WindowStartupLocation=WindowStartupLocation.CenterOwner,
            ShowInTaskbar=false,Topmost=true,ShowActivated=false,FontSize=13,FontWeight=FontWeights.Normal};
        dialog.SetResourceReference(Control.BackgroundProperty,"PcasaPanelBrush");
        dialog.SetResourceReference(Control.ForegroundProperty,"PcasaTextBrush");
        var root=new DockPanel{Margin=new Thickness(14),LastChildFill=true};
        var footer=new DockPanel{Margin=new Thickness(0,8,0,0),LastChildFill=false};
        DockPanel.SetDock(footer,Dock.Bottom);root.Children.Add(footer);
        var close=new Button{Content=UiLanguage.T("Schließen"),MinWidth=95,Height=30};
        close.Click+=(_,_)=>dialog.Close();
        dialog.PreviewKeyDown+=(_,key)=>{
            if(key.Key==Key.Escape){key.Handled=true;dialog.Close();}
        };
        DockPanel.SetDock(close,Dock.Right);footer.Children.Add(close);
        var reference=new Button{Content=UiLanguage.T("Reguläre Ausdrücke – vollständige .NET-Referenz"),Height=30,
            Margin=new Thickness(0,0,8,0)};
        reference.Click+=(_,_)=>{
            var culture=UiLanguage.Current.Code=="de"?"de-de":"en-us";
            try{Process.Start(new ProcessStartInfo("https://learn.microsoft.com/"+culture+
                "/dotnet/standard/base-types/regular-expression-language-quick-reference"){UseShellExecute=true});}
            catch(Exception ex){PCasaDiagnostics.Write("Help.Regex",ex);
                PcasaDialog.Show(dialog,ex.Message,UiLanguage.T(title),MessageBoxButton.OK,MessageBoxImage.Warning);}
        };
        footer.Children.Add(reference);
        var body=new StackPanel();
        root.Children.Add(new ScrollViewer{Content=body,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled});
        void Text(string key,bool heading=false)
        {
            var line=new TextBlock{Text=UiLanguage.T(key),TextWrapping=TextWrapping.Wrap,
                FontSize=heading?15:13,FontWeight=heading?FontWeights.SemiBold:FontWeights.Normal,
                Margin=new Thickness(0,heading?12:2,0,heading?6:5)};
            body.Children.Add(line);
        }
        void Section(string heading,(string Pattern,string Explanation)[] entries)
        {
            Text(heading,true);
            foreach(var entry in entries)
            {
                var row=new Grid{Margin=new Thickness(0,0,5,4)};
                row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(2,GridUnitType.Star)});
                row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(3,GridUnitType.Star)});
                var pattern=new TextBox{Text=entry.Pattern,IsReadOnly=true,TextWrapping=TextWrapping.Wrap,
                    VerticalScrollBarVisibility=ScrollBarVisibility.Disabled,Margin=new Thickness(0,0,8,0),Padding=new Thickness(4),
                    FontWeight=FontWeights.Normal};
                row.Children.Add(pattern);
                var explanation=new TextBlock{Text=UiLanguage.T(entry.Explanation),TextWrapping=TextWrapping.Wrap,
                    VerticalAlignment=VerticalAlignment.Center,FontWeight=FontWeights.Normal};
                Grid.SetColumn(explanation,1);row.Children.Add(explanation);body.Children.Add(row);
            }
        }
        Text("Die Suche arbeitet auf dem Namensmuster ohne Dateiendung, vor Zeichenentfernung, Präfix, Suffix und Schreibweise. Schreibweise wird standardmäßig beachtet; (?i) ignoriert sie. Alle Treffer werden ersetzt. Ein leeres Ersetzen-Feld löscht die Treffer. Pro Musterprüfung gilt ein Zeitlimit; ungültige Dateinamen werden nicht übernommen.");
        Section("Beispiele für Dateinamen",new (string Pattern,string Explanation)[]
        {
            ("^IMG_ → (leer)","IMG_20260101 → 20260101; entfernt nur das Präfix."),
            ("\\s+ → _","Sommer  Urlaub → Sommer_Urlaub; ersetzt Leerraum."),
            ("_+$ → (leer)","Urlaub___ → Urlaub; entfernt Unterstriche am Ende."),
            ("^(\\d{4})(\\d{2})(\\d{2}) → $1-$2-$3","20260101 → 2026-01-01; formatiert ein Datum."),
            ("(?i)urlaub → Reise","URLAUB_01 → Reise_01; ignoriert Groß-/Kleinschreibung.")
        });
        Section("Zeichen und Zeichenklassen",new (string Pattern,string Explanation)[]
        {
            ("abc","Wörtliche Zeichenfolge."),
            (".","Ein beliebiges Zeichen, außer Zeilenumbruch (mit s auch Zeilenumbruch)."),
            ("[abc] [a-z] [^abc] [a-z-[aeiou]]","Auswahl, Bereich, Ausschluss und Klassensubtraktion."),
            ("\\d \\D","Ziffer bzw. Nichtziffer (Unicode)."),
            ("\\w \\W","Wortzeichen bzw. kein Wortzeichen."),
            ("\\s \\S","Leerraum bzw. kein Leerraum."),
            ("\\p{Lu} \\p{L} \\p{IsGreek} \\P{L}","Unicode-Kategorie oder benannter Block; P negiert die Klasse. Weitere Kategorien siehe vollständige Referenz."),
            ("\\ * + ? { } [ ] ( ) . ^ $ |","Sonderzeichen mit vorangestelltem Rückstrich suchen, z. B. \\. für einen Punkt oder \\\\ für einen Rückstrich."),
            ("\\a \\b \\e \\f \\n \\r \\t \\v","Steuerzeichen; \\b bedeutet innerhalb einer Zeichenklasse Rückschritt."),
            ("\\xNN \\uNNNN \\cX \\nnn","Hexadezimal, Unicode-Codeeinheit, Steuerzeichen oder Oktalwert.")
        });
        Section("Positionen und Wiederholung",new (string Pattern,string Explanation)[]
        {
            ("^ $ \\A \\Z \\z","Anfang und Ende (Zeilen- bzw. Eingabegrenzen; \\z nur absolutes Ende)."),
            ("\\b \\B \\G","Wortgrenze, keine Wortgrenze, Ende des vorherigen Treffers bzw. Startposition."),
            ("? * +","Null oder eins; null oder mehr; eins oder mehr."),
            ("{n} {n,} {n,m}","Genau n, mindestens n, n bis m Wiederholungen."),
            ("?? *? +? {n}? {n,}? {n,m}?","Nicht-gierige Varianten: möglichst wenige Zeichen erfassen.")
        });
        Section("Gruppen und Bedingungen",new (string Pattern,string Explanation)[]
        {
            ("(…) (?:…) (?<name>…) (?'name'…)","Erfassende, nicht erfassende und benannte Gruppen."),
            ("\\1 \\k<name> \\k'name'","Rückverweis auf eine vorherige Gruppe im Suchmuster."),
            ("a|b","Alternative a oder b."),
            ("(?=…) (?!…) (?<=…) (?<!…)","Positive/negative Vorschau und Rückschau ohne Zeichenverbrauch."),
            ("(?>…)","Atomare Gruppe ohne Rücksprung in die Gruppe."),
            ("(?<a-b>…) (?<-b>…)","Ausgleichsgruppen für verschachtelte Strukturen."),
            ("(?(name)ja|nein) (?(ausdruck)ja|nein)","Bedingung anhand einer Gruppe oder einer prüfenden Teilregel."),
            ("(?imnsx-imnsx) (?i:…)","Optionen ein-/ausschalten: i ignoriert Schreibweise, m Zeilenmodus, n nur benannte Gruppen, s Punkt auch für Zeilenumbruch, x ignoriert unmaskierten Leerraum."),
            ("(?#Kommentar) # Kommentar","Inline-Kommentar; # bis Zeilenende nur bei Option x.")
        });
        Section("Ersetzen: Platzhalter",new (string Pattern,string Explanation)[]
        {
            ("$1 $2 ${name}","Text einer nummerierten oder benannten Gruppe. ${1} grenzt eine Nummer eindeutig ab."),
            ("$&","Der gesamte aktuelle Treffer."),
            ("$$","Ein wörtliches Dollarzeichen."),
            ("$` $'","Text vor bzw. nach dem Treffer."),
            ("$+ $_","Letzte erfasste Gruppe bzw. gesamte Eingabe."),
            ("(leeres Feld)","Entfernt jeden Treffer. $-Platzhalter gelten nur beim Ersetzen, nicht beim Suchen.")
        });
        Text("Die vollständige Microsoft-Referenz erläutert auch Sonderfälle, Unicode-Kategorien und alle Sprachoptionen.");
        dialog.Content=root;
        _regexHelpWindow=dialog;
        dialog.Closed+=(_,_)=>{if(ReferenceEquals(_regexHelpWindow,dialog))_regexHelpWindow=null;};
        try { dialog.Show(); }
        catch { _regexHelpWindow=null; throw; }
    }
}

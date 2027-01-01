using System.IO;
using System.Windows;
using System.Windows.Controls;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private sealed record SaveConflictChoice(NameConflict Choice, bool ApplyAll);
    private SaveConflictChoice AskSaveConflict(string path, bool multiple, bool canReplace)
    {
        var result = new SaveConflictChoice(NameConflict.Cancel, false);
        var dialog = new Window
        {
            Owner = this, Title = UiLanguage.T("Datei bereits vorhanden"),
            Width = 520, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false
        };
        dialog.SetResourceReference(Window.BackgroundProperty, "PcasaPanelBrush");
        dialog.SetResourceReference(Window.ForegroundProperty, "PcasaTextBrush");
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = UiLanguage.T("Am Ziel existiert bereits:") + "\n" + path,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,12) });
        var all = new CheckBox { Content = UiLanguage.T("Für alle weiteren Konflikte übernehmen"),
            Visibility = multiple ? Visibility.Visible : Visibility.Collapsed,
            Margin = new Thickness(0,0,0,12) };
        panel.Children.Add(all);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var (caption, choice) in new[] {
            (UiLanguage.T("Abbrechen"), NameConflict.Cancel),
            (UiLanguage.T("Beide behalten"), NameConflict.KeepBoth),
            (UiLanguage.T("Überschreiben"), NameConflict.Replace) })
        {
            var button = new Button { Content = caption, Margin = new Thickness(4,0,0,0),
                MinWidth = 100, Height = 30, IsCancel = choice == NameConflict.Cancel,
                IsEnabled = choice != NameConflict.Replace || canReplace };
            button.Click += (_, _) => { result = new SaveConflictChoice(choice, all.IsChecked == true); dialog.Close(); };
            buttons.Children.Add(button);
        }
        panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.ShowDialog();
        return result;
    }

    private async Task<RawOutputTarget[]?> ChooseSaveTargetsAsync(
        string[] desired, IReadOnlyCollection<string>? protectedPaths = null, bool internalCopy = false,
        RawOutputCollision collision = RawOutputCollision.Ask,
        Func<string,IReadOnlySet<string>,string>? nextCopyName = null)
    {
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targets = new List<RawOutputTarget>();
        NameConflict? all = null;
        for (var i = 0; i < desired.Length; i++)
        {
            var target = desired[i];
            var occupied = reserved.Contains(target);
            var protectedPath = protectedPaths?.Contains(target,StringComparer.OrdinalIgnoreCase) == true;
            var (presence,directory) = await Task.Run(() =>
            {
                var state=SourceFilePresence.Probe(target);
                return (state,state==FilePresence.Present&&Directory.Exists(target));
            });
            string? hash = null;
            if (occupied || protectedPath || presence == FilePresence.Present)
            {
                bool canReplace = !occupied && !directory && !protectedPath;
                var policy = collision;
                if (policy == RawOutputCollision.Ask)
                {
                    var choice = all is { } previous && (previous != NameConflict.Replace || canReplace)
                        ? new SaveConflictChoice(previous, true)
                        : AskSaveConflict(target, desired.Length > 1, canReplace);
                    if (choice.Choice == NameConflict.Cancel) return null;
                    if (choice.ApplyAll) all = choice.Choice;
                    policy = choice.Choice == NameConflict.Replace ? RawOutputCollision.Overwrite : RawOutputCollision.Copy;
                }
                if (policy == RawOutputCollision.Copy && internalCopy)
                    target = await Task.Run(() => JpegCropWriter.GetAvailableCopyPath(protectedPaths!.Single()));
                else if (policy == RawOutputCollision.Copy && nextCopyName is not null)
                    target = await Task.Run(() => nextCopyName(target,reserved.Concat(protectedPaths??Array.Empty<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase)));
                else
                {
                    var resolved = await Task.Run(() => RawDevelopment.ResolveOccupiedTarget(
                        i, target, policy, canReplace, reserved));
                    if (resolved is null) continue;
                    target = resolved.Target;
                    hash = resolved.ExistingHash;
                }
            }
            reserved.Add(target);
            targets.Add(new RawOutputTarget(i, target, hash));
        }
        return targets.ToArray();
    }
}

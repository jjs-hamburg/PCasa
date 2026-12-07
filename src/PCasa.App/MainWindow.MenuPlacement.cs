using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace PCasa.App;

internal static class MenuPopupPlacement
{
    internal static void Configure(object sender)
    {
        if(sender is not Popup popup||popup.PlacementTarget is not MenuItem owner)return;
        // Custom placement bypasses the system's left-handed menu
        // preference. WPF chooses the first fully visible candidate, then
        // the candidate with the most available monitor area.
        popup.CustomPopupPlacementCallback=(size,target,offset)=>
            owner.Role is MenuItemRole.TopLevelHeader
                ?new[]{new CustomPopupPlacement(new Point(0,target.Height),PopupPrimaryAxis.None),
                       new CustomPopupPlacement(new Point(0,-size.Height),PopupPrimaryAxis.None)}
                :new[]{new CustomPopupPlacement(new Point(target.Width,0),PopupPrimaryAxis.None),
                       new CustomPopupPlacement(new Point(-size.Width,0),PopupPrimaryAxis.None)};
    }
}
public partial class MainWindow
{
    private void MenuPopup_Loaded(object sender,RoutedEventArgs e)
        =>MenuPopupPlacement.Configure(sender);
}

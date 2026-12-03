using System.Windows.Input;

namespace PCasa.App;
public partial class MainWindow
{
    private void PersonInformationScroll_PreviewMouseWheel(object sender,MouseWheelEventArgs e)
    {
        if(!_gedcomToolbar||(Keyboard.Modifiers&ModifierKeys.Control)==0)return;
        ThumbnailSizeSlider.Value=Math.Clamp(ThumbnailSizeSlider.Value+(e.Delta>0?5:-5),25,150);
        e.Handled=true;
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

// Shared read-only original viewer for modal correction/portrait review.
// Zoom and pan are independent of the gallery's currently active filter.
internal static class FaceReviewPhotoWindow
{
    internal static void Show(Window owner,LocalDatabase database,long imageId,FacePersonOperations.Face? face)
    {
        var window=new Window{Owner=owner,Title=UiLanguage.T("Foto öffnen"),Width=1050,Height=780,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false};
        window.SetResourceReference(Window.BackgroundProperty,"PcasaPanelBrush");
        var scroller=new ScrollViewer{HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto,PanningMode=PanningMode.Both};
        var canvas=new Canvas{HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center};
        var photo=new Image{Stretch=Stretch.Fill};
        var marker=new System.Windows.Shapes.Rectangle{Stroke=Brushes.White,StrokeThickness=2,IsHitTestVisible=false,
            Visibility=face is null?Visibility.Collapsed:Visibility.Visible};
        canvas.Children.Add(photo);canvas.Children.Add(marker);scroller.Content=canvas;window.Content=scroller;
        using var cancel=new CancellationTokenSource();
        double zoom=1;
        void Layout()
        {
            if(photo.Source is not BitmapSource bitmap||scroller.ViewportWidth<=0||scroller.ViewportHeight<=0)return;
            double fit=Math.Min(scroller.ViewportWidth/bitmap.PixelWidth,scroller.ViewportHeight/bitmap.PixelHeight);
            double w=bitmap.PixelWidth*fit*zoom,h=bitmap.PixelHeight*fit*zoom;
            canvas.Width=photo.Width=w;canvas.Height=photo.Height=h;
            if(face is not null)
            {
                Canvas.SetLeft(marker,face.X*w);Canvas.SetTop(marker,face.Y*h);
                marker.Width=face.Width*w;marker.Height=face.Height*h;
            }
        }
        window.SizeChanged+=(_,_)=>Layout();
        scroller.PreviewMouseWheel+=(_,e)=>{
            if(photo.Source is null)return;
            var point=e.GetPosition(canvas);
            double x=point.X/Math.Max(1,canvas.Width),y=point.Y/Math.Max(1,canvas.Height);
            zoom=Math.Clamp(zoom*Math.Pow(1.2,e.Delta/120d),1,32);Layout();scroller.UpdateLayout();
            scroller.ScrollToHorizontalOffset(Math.Max(0,x*canvas.Width-scroller.ViewportWidth/2));
            scroller.ScrollToVerticalOffset(Math.Max(0,y*canvas.Height-scroller.ViewportHeight/2));e.Handled=true;
        };
        Point start=default;double left=0,top=0;bool dragging=false;
        photo.MouseLeftButtonDown+=(_,e)=>{start=e.GetPosition(scroller);left=scroller.HorizontalOffset;top=scroller.VerticalOffset;dragging=photo.CaptureMouse();e.Handled=true;};
        photo.MouseMove+=(_,e)=>{if(!dragging||e.LeftButton!=MouseButtonState.Pressed)return;var d=e.GetPosition(scroller)-start;scroller.ScrollToHorizontalOffset(left-d.X);scroller.ScrollToVerticalOffset(top-d.Y);};
        photo.MouseLeftButtonUp+=(_,_)=>{dragging=false;photo.ReleaseMouseCapture();};
        photo.LostMouseCapture+=(_,_)=>dragging=false;
        window.Closed+=(_,_)=>cancel.Cancel();
        window.Loaded+=async (_,_)=>{
            try
            {
                var token=cancel.Token;
                var loaded=await Task.Run(()=>{
                    var info=new PhotoViewerImageRepository(database).Get(imageId)??throw new InvalidOperationException("Image not in catalog.");
                    var result=PhotoViewerImageLoader.LoadVerified(info,32768,token);
                    if(info.ContentFingerprint is not null&&!info.ContentFingerprint.AsSpan().SequenceEqual(result.Hash))
                        throw new InvalidOperationException("Image content changed.");
                    return result.Bitmap;
                },token);
                if(!token.IsCancellationRequested){photo.Source=loaded;Layout();}
            }
            catch(OperationCanceledException){}
            catch(Exception ex){PCasaDiagnostics.Write("Face.ReviewPhoto",ex);if(window.IsVisible)PcasaDialog.Show(window,UiLanguage.T("Bild konnte nicht geladen werden."),"PCasa",MessageBoxButton.OK,MessageBoxImage.Warning);}
        };
        window.ShowDialog();
    }
}

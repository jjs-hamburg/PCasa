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
    // Single decoded preview per work area; the gesture's cancellation
    // never publishes a late result for another source.
    internal sealed class HoldPhotoCache
    {
        private long _id;
        private BitmapSource? _bitmap;
        internal BitmapSource? Get(long id)
        {
            if(_id!=id){_id=id;_bitmap=null;}
            return _bitmap;
        }
        internal void Remember(long id,BitmapSource bitmap)
        {if(_id==id)_bitmap=bitmap;}
        internal void Clear(){_id=0;_bitmap=null;}
    }

    // A held tile is a transient preview, not gallery navigation. The
    // originating control retains capture and a short click is committed only on release.
    internal static void BeginHold(FrameworkElement element,MouseButtonEventArgs e,Window owner,
        LocalDatabase database,long imageId,double x,double y,double w,double h,Action<ModifierKeys> shortClick,
        Func<bool>? stillCurrent=null,FrameworkElement? captureHost=null,Grid? inlineHost=null,HoldPhotoCache? photoCache=null,bool showBounds=true,Action<bool>? gestureState=null,Action<ModifierKeys>? drag=null,Action? heldClick=null)
    {
        if(e.LeftButton!=MouseButtonState.Pressed)return;
        var modifiers=Keyboard.Modifiers;
        var capture=captureHost??element;
        var start=e.GetPosition(capture);
        if(!capture.CaptureMouse())return;
        e.Handled=true;
        gestureState?.Invoke(true);
        var timer=new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Input)
            {Interval=TimeSpan.FromMilliseconds(350)};
        var cancellation=new CancellationTokenSource();
        var token=cancellation.Token;
        Window? preview=null;
        Grid? inlinePreview=null;
        bool held=false,finished=false,invalidated=false;
        void Finish(bool click)
        {
            if(finished)return;
            finished=true;timer.Stop();cancellation.Cancel();
            capture.RemoveHandler(UIElement.PreviewMouseLeftButtonUpEvent,new MouseButtonEventHandler(Up));
            capture.RemoveHandler(UIElement.PreviewMouseMoveEvent,new MouseEventHandler(Move));
            capture.LostMouseCapture-=Lost;element.Unloaded-=Unloaded;owner.Closed-=OwnerClosed;
            owner.Deactivated-=OwnerDeactivated;
            element.DataContextChanged-=Recycled;
            if(capture.IsMouseCaptured)capture.ReleaseMouseCapture();
            if(inlinePreview is not null){inlineHost?.Children.Remove(inlinePreview);inlinePreview=null;}
            var window=preview;preview=null;window?.Close();
            cancellation.Dispose();
            try
            {
                if(click&&!invalidated&&element.IsLoaded&&(stillCurrent?.Invoke()??true))
                {
                    if(held)heldClick?.Invoke();else shortClick(modifiers);
                }
            }
            finally{gestureState?.Invoke(false);}
        }
        void Up(object sender,MouseButtonEventArgs args)
        {
            args.Handled=true;
            if(held){Finish(true);return;}
            var p=args.GetPosition(element);
            Finish(p.X>=0&&p.Y>=0&&p.X<=element.ActualWidth&&p.Y<=element.ActualHeight);
        }
        void Move(object sender,MouseEventArgs args)
        {
            if(held&&(drag is null||heldClick is not null))return;
            var p=args.GetPosition(capture);
            if(Math.Abs(p.X-start.X)>SystemParameters.MinimumHorizontalDragDistance||
               Math.Abs(p.Y-start.Y)>SystemParameters.MinimumVerticalDragDistance)
            {
                if(drag is not null&&(stillCurrent?.Invoke()??true)&&element.IsLoaded)
                {Finish(false);args.Handled=true;drag(modifiers);}
                else InvalidateTile();
            }
        }
        void Lost(object sender,MouseEventArgs args)
        {
            // The input manager can transfer capture when the non-activated
            // preview window appears. While held, the timer owns release.
            if(!held||inlineHost is not null)Finish(false);
        }
        void OwnerDeactivated(object? sender,EventArgs args)
        {if(inlineHost is not null)Finish(false);}
        // A virtualized tile can disappear under the mouse. Its stable
        // list capture must still consume the original release, never
        // reinterpret it as a click on the replacement tile.
        void InvalidateTile()
        {
            invalidated=true;
            if(!ReferenceEquals(capture,element)&&capture.IsLoaded&&Mouse.LeftButton==MouseButtonState.Pressed)
            {
                held=true;
                cancellation.Cancel();
                timer.Interval=TimeSpan.FromMilliseconds(25);
                return;
            }
            Finish(false);
        }
        void Recycled(object sender,DependencyPropertyChangedEventArgs args)
        {if(stillCurrent is not null&&!stillCurrent())InvalidateTile();}
        void Unloaded(object sender,RoutedEventArgs args)=>InvalidateTile();
        void OwnerClosed(object? sender,EventArgs args)=>Finish(false);
        async void Tick(object? sender,EventArgs args)
        {
            if(Mouse.LeftButton!=MouseButtonState.Pressed){Finish(held);return;}
            if(stillCurrent is not null&&!stillCurrent()){InvalidateTile();return;}
            if(held)return;
            held=true;timer.Interval=TimeSpan.FromMilliseconds(25);
            var image=new Image{Stretch=Stretch.Uniform};
            var overlay=new Canvas{IsHitTestVisible=false};
            var border=new System.Windows.Shapes.Rectangle{Stroke=Brushes.White,StrokeThickness=1.5};
            if(showBounds)overlay.Children.Add(border);
            var root=new Grid{Background=Brushes.Black};root.Children.Add(image);root.Children.Add(overlay);
            Window? window=null;
            if(inlineHost is null)
            {
                window=new Window{Owner=owner,WindowStyle=WindowStyle.None,ResizeMode=ResizeMode.NoResize,
                    WindowState=WindowState.Maximized,ShowInTaskbar=false,ShowActivated=false,Topmost=true,
                    Background=Brushes.Black,Content=root};
                preview=window;
            }
            void Layout()
            {
                if(image.Source is not BitmapSource bitmap||root.ActualWidth<=0||root.ActualHeight<=0)return;
                double scale=Math.Min(root.ActualWidth/bitmap.PixelWidth,root.ActualHeight/bitmap.PixelHeight);
                double iw=bitmap.PixelWidth*scale,ih=bitmap.PixelHeight*scale;
                Canvas.SetLeft(border,(root.ActualWidth-iw)/2+x*iw);
                Canvas.SetTop(border,(root.ActualHeight-ih)/2+y*ih);
                border.Width=w*iw;border.Height=h*ih;
            }
            root.SizeChanged+=(_,_)=>Layout();
            BitmapSource? local=null;
            try
            {
                if(inlineHost is not null)
                {
                    inlinePreview=root;
                    AttachInlinePreview(inlineHost,root);
                }
                else if(window is not null)
                {
                    window.PreviewMouseLeftButtonUp+=(_,args)=>{args.Handled=true;Finish(true);};
                    window.Closed+=(_,_)=>{if(ReferenceEquals(preview,window)){preview=null;Finish(false);}};
                    window.Show();
                }
                if(photoCache?.Get(imageId) is BitmapSource cached)
                {image.Source=cached;Layout();return;}
                local=await Task.Run(()=>{
                    using var reader=new FacePreviewReader(database);
                    return reader.ReadLocalPhotoPreviews(new[]{imageId},token).GetValueOrDefault(imageId);
                },token);
                if(token.IsCancellationRequested)return;
                if(local is not null){image.Source=local;Layout();}
                var full=await Task.Run(()=>{
                    var info=new PhotoViewerImageRepository(database).Get(imageId);
                    return info is null?null:PhotoViewerImageLoader.Load(info,2400,token);
                },token);
                if(!token.IsCancellationRequested&&full is not null)
                {photoCache?.Remember(imageId,full);image.Source=full;Layout();}
                else if(!token.IsCancellationRequested&&local is not null)
                    photoCache?.Remember(imageId,local);
                else if(!token.IsCancellationRequested&&local is null)
                {
                    Finish(false);
                    PcasaDialog.Show(owner,UiLanguage.T("Bild konnte nicht geladen werden."),"PCasa",MessageBoxButton.OK,MessageBoxImage.Warning);
                }
            }
            catch(OperationCanceledException){}
            catch(Exception ex)
            {
                PCasaDiagnostics.Write("Face.HoldPreview",ex);
                if(token.IsCancellationRequested)return;
                if(local is not null){photoCache?.Remember(imageId,local);return;}
                Finish(false);
                PcasaDialog.Show(owner,UiLanguage.T("Bild konnte nicht geladen werden.")+"\n"+ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Warning);
            }
        }
        capture.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent,new MouseButtonEventHandler(Up),true);
        capture.AddHandler(UIElement.PreviewMouseMoveEvent,new MouseEventHandler(Move),true);
        capture.LostMouseCapture+=Lost;element.Unloaded+=Unloaded;owner.Closed+=OwnerClosed;
        owner.Deactivated+=OwnerDeactivated;
        element.DataContextChanged+=Recycled;
        timer.Tick+=Tick;timer.Start();
    }

    // Same visual tree and capture owner: no activated window, no modal
    // loop and no mouse-transparent top-level HWND stealing the gesture.
    internal static void AttachInlinePreview(Grid host,Grid preview)
    {
        preview.IsHitTestVisible=false;
        Grid.SetRowSpan(preview,Math.Max(1,host.RowDefinitions.Count));
        Grid.SetColumnSpan(preview,Math.Max(1,host.ColumnDefinitions.Count));
        Panel.SetZIndex(preview,int.MaxValue);
        host.Children.Add(preview);
    }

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

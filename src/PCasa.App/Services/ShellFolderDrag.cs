using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows;
using NativeDataObject=System.Runtime.InteropServices.ComTypes.IDataObject;

namespace PCasa.App.Services;

// Native Shell directory identity, plus the existing PCasa internal format.
// A real Shell IDataObject accepts CFSTR_LOGICALPERFORMEDDROPEFFECT; the
// WPF DoDragDrop result alone cannot distinguish optimized moves from copies.
internal sealed class ShellFolderDrag : IDisposable
{
    private readonly NativeDataObject _native;
    private readonly NativeDataObject _dragData;
    public DataObject Data {get;}

    public ShellFolderDrag(string folder,DataObject internalData) : this(folder,internalData,null) {}

    public ShellFolderDrag(string folder,DataObject internalData,Action? materialize)
    {
        IntPtr parent=IntPtr.Zero,item=IntPtr.Zero;
        try
        {
            Marshal.ThrowExceptionForHR(SHParseDisplayName(Path.GetDirectoryName(folder)!,IntPtr.Zero,out parent,0,out _));
            Marshal.ThrowExceptionForHR(SHParseDisplayName(folder,IntPtr.Zero,out item,0,out _));
            var iid=typeof(NativeDataObject).GUID;
            Marshal.ThrowExceptionForHR(SHCreateDataObject(parent,1,[ILFindLastID(item)],
                (NativeDataObject)internalData,ref iid,out var native));
            _native=native;
            _dragData=materialize is null?native:new DeferredShellData(native,materialize);
            Data=new DataObject((object)_dragData);
            // A virtual folder has no drive of its own. Default to copy;
            // Windows Shift explicitly requests Move, Ctrl requests Copy.
            SetEffect("Preferred DropEffect",(int)DragDropEffects.Copy);
        }
        finally
        {
            Marshal.FreeCoTaskMem(item);
            Marshal.FreeCoTaskMem(parent);
        }
    }

    // Querying formats and reading PCasa's private folder ID must never
    // copy photos. Only a native target asking for actual file identity
    // receives a fully materialized directory. A failed preparation must
    // not expose the empty/partially copied staging directory.
    private sealed class DeferredShellData(NativeDataObject native,Action materialize) : NativeDataObject
    {
        private bool ready;
        private Exception? failure;
        private void Prepare(FORMATETC format)
        {
            var name=DataFormats.GetDataFormat((ushort)format.cfFormat).Name;
            if(name is not ("FileDrop" or "Shell IDList Array" or "FileName" or "FileNameW" or
                "FileGroupDescriptor" or "FileGroupDescriptorW" or "FileContents"))return;
            if(ready)return;
            if(failure is not null)throw new COMException(failure.Message,unchecked((int)0x80004005));
            try{materialize();ready=true;}
            catch(Exception ex){failure=ex;throw new COMException(ex.Message,unchecked((int)0x80004005));}
        }
        public void GetData(ref FORMATETC format,out STGMEDIUM medium)
        {Prepare(format);native.GetData(ref format,out medium);}
        public void GetDataHere(ref FORMATETC format,ref STGMEDIUM medium)
        {Prepare(format);native.GetDataHere(ref format,ref medium);}
        public int QueryGetData(ref FORMATETC format)=>native.QueryGetData(ref format);
        public int GetCanonicalFormatEtc(ref FORMATETC input,out FORMATETC output)=>native.GetCanonicalFormatEtc(ref input,out output);
        public void SetData(ref FORMATETC format,ref STGMEDIUM medium,bool release)=>native.SetData(ref format,ref medium,release);
        public IEnumFORMATETC EnumFormatEtc(DATADIR direction)=>native.EnumFormatEtc(direction);
        public int DAdvise(ref FORMATETC format,ADVF flags,IAdviseSink sink,out int connection)=>native.DAdvise(ref format,flags,sink,out connection);
        public void DUnadvise(int connection)=>native.DUnadvise(connection);
        public int EnumDAdvise(out IEnumSTATDATA enumerator)=>native.EnumDAdvise(out enumerator);
    }

    private static FORMATETC EffectFormat(string name)=>new()
    {
        cfFormat=unchecked((short)DataFormats.GetDataFormat(name).Id),
        dwAspect=DVASPECT.DVASPECT_CONTENT,lindex=-1,tymed=TYMED.TYMED_HGLOBAL
    };

    private void SetEffect(string name,int value)
    {
        var format=EffectFormat(name);
        var memory=GlobalAlloc(0x0042,(UIntPtr)4);
        if(memory==IntPtr.Zero)throw new OutOfMemoryException();
        var medium=new STGMEDIUM{tymed=TYMED.TYMED_HGLOBAL,unionmember=memory};
        try
        {
            var pointer=GlobalLock(memory);
            if(pointer==IntPtr.Zero)throw new IOException("Cannot initialize shell drop effect.");
            try{Marshal.WriteInt32(pointer,value);}finally{GlobalUnlock(memory);}
            _native.SetData(ref format,ref medium,true);
            medium=default; // ownership transferred to Shell
        }
        finally{if(medium.unionmember!=IntPtr.Zero)ReleaseStgMedium(ref medium);}
    }

    private int ReadEffect(string name)
    {
        var format=EffectFormat(name);
        if(_native.QueryGetData(ref format)!=0)return 0;
        try
        {
            _native.GetData(ref format,out var medium);
            try
            {
                if(medium.tymed!=TYMED.TYMED_HGLOBAL||medium.unionmember==IntPtr.Zero||GlobalSize(medium.unionmember).ToUInt64()<4)return 0;
                var pointer=GlobalLock(medium.unionmember);
                if(pointer==IntPtr.Zero)return 0;
                try{return Marshal.ReadInt32(pointer);}finally{GlobalUnlock(medium.unionmember);}
            }
            finally{ReleaseStgMedium(ref medium);}
        }
        catch(COMException){return 0;}
    }

    // Use the Shell's own IDropSource and drag image/feedback. WPF's
    // generic DoDragDrop source does not supply a Shell drag image.
    public void Drag(IntPtr hwnd)
    {
        Marshal.ThrowExceptionForHR(SHDoDragDrop(hwnd,_dragData,IntPtr.Zero,
            (uint)(DragDropEffects.Copy|DragDropEffects.Move),out _));
    }

    public bool ConfirmedMove
    {
        get
        {
            // Recycle Bin and other special explicitly identified shell
            // targets are not a physical-folder materialization.
            var target=EffectFormat("TargetCLSID");
            return _native.QueryGetData(ref target)!=0&&
                (ReadEffect("Logical Performed DropEffect")&7)==(int)DragDropEffects.Move;
        }
    }
    public void Dispose(){if(Marshal.IsComObject(_native))Marshal.ReleaseComObject(_native);}

    [DllImport("shell32.dll",ExactSpelling=true)]
    private static extern int SHDoDragDrop(IntPtr hwnd,[MarshalAs(UnmanagedType.Interface)] NativeDataObject data,
        IntPtr dropSource,uint effects,out uint effect);

    [DllImport("shell32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern int SHParseDisplayName(string name,IntPtr binding,out IntPtr pidl,uint mask,out uint attributes);
    [DllImport("shell32.dll",ExactSpelling=true)]
    private static extern IntPtr ILFindLastID(IntPtr pidl);
    [DllImport("shell32.dll",ExactSpelling=true)]
    private static extern int SHCreateDataObject(IntPtr parent,uint count,[MarshalAs(UnmanagedType.LPArray,SizeParamIndex=1)] IntPtr[] children,
        NativeDataObject inner,ref Guid iid,[MarshalAs(UnmanagedType.Interface)] out NativeDataObject result);
    [DllImport("kernel32.dll",ExactSpelling=true)] private static extern IntPtr GlobalAlloc(uint flags,UIntPtr size);
    [DllImport("kernel32.dll",ExactSpelling=true)] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll",ExactSpelling=true)] private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32.dll",ExactSpelling=true)] private static extern UIntPtr GlobalSize(IntPtr memory);
    [DllImport("ole32.dll",ExactSpelling=true)] private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
}

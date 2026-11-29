using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows;
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;
using DataObject = System.Windows.DataObject;

namespace LocalClip.App.Services;

/// <summary>
/// Builds drag data as a shell data object (SHCreateDataObject) so
/// IDragSourceHelper can store its drag image on it: a WPF DataObject's COM SetData
/// is not implemented, so the helper fails quietly there. The object carries CF_HDROP
/// for the share file and, best-effort, a premultiplied 32bpp DIB of the thumbnail.
/// Every failure returns null (the caller falls back to plain file data) and never
/// throws into DoDragDrop. Not yet run on Windows (built on macOS).
/// </summary>
internal static class ShellDragData
{
    private const short CfHdrop = 15;
    private const int DropFilesHeaderBytes = 20; // DWORD pFiles; POINT pt; BOOL fNC; BOOL fWide
    private const int MaxImageWidth = 192;

    [DllImport("shell32.dll")]
    private static extern int SHCreateDataObject(IntPtr pidlFolder, uint cidl, IntPtr apidl, IntPtr innerDataObject,
        in Guid riid, out IntPtr dataObject);

    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr handle);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GlobalUnlock(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr handle);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, in BitmapInfoHeader header, uint usage,
        out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(IntPtr handle);

    private const uint GmemMoveableZeroInit = 0x0042;

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
    }

    [ComImport, Guid("DE5BF786-477A-11D2-839D-00C04FD918D0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDragSourceHelper
    {
        void InitializeFromBitmap(ref ShDragImage dragImage, ComDataObject dataObject);
        void InitializeFromWindow(IntPtr hwnd, ref NativePoint point, ComDataObject dataObject);
    }

    [ComImport, Guid("4657278A-411B-11D2-839A-00C04FD918D0")]
    private class DragDropHelper { }

    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeSize { public int Width, Height; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShDragImage
    {
        public NativeSize SizeDragImage;
        public NativePoint OffsetPoint;
        public IntPtr BitmapHandle;
        public int ColorKey;
    }

    public static DataObject? TryCreate(string fullPath, string? thumbnailPath)
    {
        ComDataObject? shell = null;
        try
        {
            if (SHCreateDataObject(IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, typeof(ComDataObject).GUID, out IntPtr native) < 0 ||
                native == IntPtr.Zero)
                return null;
            try { shell = (ComDataObject)Marshal.GetObjectForIUnknown(native); }
            finally { Marshal.Release(native); }

            SetFileDrop(shell, fullPath);
            if (!string.IsNullOrWhiteSpace(thumbnailPath)) TryAttachImage(shell, thumbnailPath);

            var data = new DataObject(shell);
            if (!data.GetDataPresent(DataFormats.FileDrop, false)) return null;
            return data;
        }
        catch (Exception error) // GDI+ reports a bad image as OutOfMemoryException.
        {
            FlickLog.Write("Drag", "Shell drag data unavailable, using plain file data: " + error.Message);
            return null;
        }
    }

    private static void SetFileDrop(ComDataObject shell, string fullPath)
    {
        // DROPFILES followed by a double-null-terminated UTF-16 list (one file).
        char[] list = (fullPath + "\0\0").ToCharArray();
        int bytes = DropFilesHeaderBytes + list.Length * sizeof(char);
        IntPtr handle = GlobalAlloc(GmemMoveableZeroInit, (UIntPtr)bytes);
        if (handle == IntPtr.Zero) throw new OutOfMemoryException("Couldn't allocate drag data.");
        bool owned = false;
        try
        {
            IntPtr target = GlobalLock(handle);
            if (target == IntPtr.Zero) throw new IOException("Couldn't lock drag data.");
            try
            {
                Marshal.WriteInt32(target, 0, DropFilesHeaderBytes); // pFiles
                Marshal.WriteInt32(target, 16, 1);                    // fWide
                Marshal.Copy(list, 0, target + DropFilesHeaderBytes, list.Length);
            }
            finally { GlobalUnlock(handle); }
            var format = new FORMATETC { cfFormat = CfHdrop, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1,
                ptd = IntPtr.Zero, tymed = TYMED.TYMED_HGLOBAL };
            var medium = new STGMEDIUM { tymed = TYMED.TYMED_HGLOBAL, unionmember = handle, pUnkForRelease = null };
            shell.SetData(ref format, ref medium, true);
            owned = true; // fRelease: the data object owns the HGLOBAL now.
        }
        finally
        {
            if (!owned) GlobalFree(handle);
        }
    }

    private static void TryAttachImage(ComDataObject shell, string thumbnailPath)
    {
        IntPtr bitmap = IntPtr.Zero;
        try
        {
            if (!File.Exists(thumbnailPath)) return;
            int width, height;
            bitmap = CreatePremultipliedDib(thumbnailPath, out width, out height);
            if (bitmap == IntPtr.Zero) return;
            var image = new ShDragImage
            {
                SizeDragImage = new NativeSize { Width = width, Height = height },
                OffsetPoint = new NativePoint { X = width / 2, Y = height / 2 },
                BitmapHandle = bitmap,
                ColorKey = unchecked((int)0xFFFFFFFF) // CLR_NONE: the alpha channel is used.
            };
            var helper = (IDragSourceHelper)new DragDropHelper();
            try
            {
                helper.InitializeFromBitmap(ref image, shell);
                bitmap = IntPtr.Zero; // The shell owns the bitmap after a successful call.
            }
            finally { Marshal.ReleaseComObject(helper); }
        }
        catch (Exception error) // GDI+ reports a bad image as OutOfMemoryException.
        {
            FlickLog.Write("Drag", "Drag image unavailable: " + error.Message); // The file still drags.
        }
        finally
        {
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
        }
    }

    /// <summary>A top-down 32bpp DIB section holding premultiplied BGRA pixels, as SHDRAGIMAGE expects.</summary>
    private static IntPtr CreatePremultipliedDib(string path, out int width, out int height)
    {
        using var source = new Bitmap(path);
        width = Math.Min(MaxImageWidth, source.Width);
        height = Math.Max(1, (int)Math.Round(source.Height * (width / (double)source.Width)));
        using var scaled = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using (var graphics = Graphics.FromImage(scaled))
        {
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            graphics.DrawImage(source, 0, 0, width, height);
        }
        var header = new BitmapInfoHeader
        {
            Size = Marshal.SizeOf<BitmapInfoHeader>(), Width = width, Height = -height, // negative: top-down rows
            Planes = 1, BitCount = 32, Compression = 0 // BI_RGB
        };
        IntPtr dib = CreateDIBSection(IntPtr.Zero, header, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero) return IntPtr.Zero;
        if (bits == IntPtr.Zero) { DeleteObject(dib); return IntPtr.Zero; }
        try
        {
            var locked = scaled.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                int rowBytes = width * 4;
                var row = new byte[rowBytes];
                for (int y = 0; y < height; y++)
                {
                    Marshal.Copy(locked.Scan0 + y * locked.Stride, row, 0, rowBytes);
                    Marshal.Copy(row, 0, bits + y * rowBytes, rowBytes);
                }
            }
            finally { scaled.UnlockBits(locked); }
            return dib;
        }
        catch
        {
            DeleteObject(dib); // Never leak the HBITMAP when LockBits or a copy fails.
            throw;
        }
    }
}

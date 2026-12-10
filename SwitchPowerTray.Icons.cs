using System.Windows.Forms;
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;

public sealed partial class TrayContext
{
    private const int IconArtworkMaxBytes = 8 * 1024 * 1024;

    private static Bitmap ReadScaledIconArtwork(Stream stream, int size, int inset)
    {
        if (stream == null || stream.Length < 8 || stream.Length > IconArtworkMaxBytes || size < 8 || size > 256) return null;
        byte[] data;
        using (var buffer = new MemoryStream()) { stream.CopyTo(buffer); data = buffer.ToArray(); }
        int start = 0, length = data.Length;
        if (data[0] == 0 && data[1] == 0 && data[2] == 1 && data[3] == 0)
        {
            int count = BitConverter.ToUInt16(data,4);
            int distance = int.MaxValue;
            bool found = false;
            for (int i = 0; i < count && 22 + i*16 <= data.Length; i++)
            {
                int entry = 6 + i*16;
                int width = data[entry] == 0 ? 256 : data[entry];
                int height = data[entry+1] == 0 ? 256 : data[entry+1];
                int bytes = BitConverter.ToInt32(data,entry+8);
                int offset = BitConverter.ToInt32(data,entry+12);
                if (bytes < 24 || offset < 0 || offset > data.Length-bytes || !HasPngSignature(data, offset)) continue;
                int delta = Math.Abs(Math.Max(width,height)-size);
                if (delta >= distance) continue;
                distance = delta; start = offset; length = bytes; found = true;
            }
            if (!found)
            {
                // Older ICO files contain classic BMP frames instead of PNG.
                using (var whole = new MemoryStream(data,false))
                using (var icon = new Icon(whole,new Size(size,size)))
                using (var bmp = icon.ToBitmap()) return ScaleStraightAlpha(bmp,size,inset);
            }
        }
        if (!HasPngSignature(data,start) || length < 24)
            return null;
        uint widthHeader = BigEndian32(data,start+16), heightHeader = BigEndian32(data,start+20);
        if (widthHeader == 0 || heightHeader == 0 || widthHeader > 4096 || heightHeader > 4096) return null;
        using (var frame = new MemoryStream(data,start,length,false))
        using (var src = new Bitmap(frame)) return ScaleStraightAlpha(src,size,inset);
    }

    private static bool HasPngSignature(byte[] bytes, int offset)
    {
        return offset >= 0 && offset <= bytes.Length - 8 &&
            bytes[offset] == 0x89 && bytes[offset+1] == 0x50 && bytes[offset+2] == 0x4e && bytes[offset+3] == 0x47 &&
            bytes[offset+4] == 13 && bytes[offset+5] == 10 && bytes[offset+6] == 26 && bytes[offset+7] == 10;
    }

    private static uint BigEndian32(byte[] data, int i)
    {
        return ((uint)data[i]<<24) | ((uint)data[i+1]<<16) | ((uint)data[i+2]<<8) | data[i+3];
    }

    private static Bitmap ScaleStraightAlpha(Bitmap src, int size, int inset)
    {
        var result = new Bitmap(size,size,PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(result))
        {
            g.Clear(Color.Transparent);
            g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            using (var edge = new ImageAttributes())
            {
                edge.SetWrapMode(System.Drawing.Drawing2D.WrapMode.TileFlipXY);
                double ratio = Math.Min((size-2.0*inset)/src.Width,(size-2.0*inset)/src.Height);
                int w = Math.Max(1,(int)Math.Round(src.Width*ratio)), h = Math.Max(1,(int)Math.Round(src.Height*ratio));
                g.DrawImage(src, new Rectangle((size-w)/2,(size-h)/2,w,h), 0,0,src.Width,src.Height,GraphicsUnit.Pixel,edge);
            }
        }
        return result;
    }

    private static Icon MakeOwnedTrayIcon(Bitmap bitmap)
    {
        // Build an ordinary 32-bit DIB-backed ICO, avoiding an HICON wrapped
        // around a disposed temporary bitmap or a PNG-backed GDI clone.
        int width=bitmap.Width, height=bitmap.Height;
        int maskStride=((width+31)/32)*4, dibSize=40+width*height*4+maskStride*height;
        using (var stream = new MemoryStream())
        using (var w = new BinaryWriter(stream))
        {
            w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)1);
            w.Write((byte)width); w.Write((byte)height); w.Write((byte)0); w.Write((byte)0);
            w.Write((ushort)1); w.Write((ushort)32); w.Write(dibSize); w.Write(22);
            w.Write(40); w.Write(width); w.Write(height*2);
            w.Write((ushort)1); w.Write((ushort)32); w.Write(0);
            w.Write(width*height*4+maskStride*height);
            w.Write(0); w.Write(0); w.Write(0); w.Write(0);
            byte[] mask = new byte[maskStride*height];
            for (int y=height-1;y>=0;y--)
                for (int x=0;x<width;x++)
                {
                    Color pixel=bitmap.GetPixel(x,y);
                    w.Write(pixel.B); w.Write(pixel.G); w.Write(pixel.R); w.Write(pixel.A);
                    if (pixel.A == 0) mask[(height-1-y)*maskStride+x/8] |= (byte)(0x80>>(x%8));
                }
            w.Write(mask);
            w.Flush();
            stream.Position=0;
            return new Icon(stream,new Size(width,height));
        }
    }

    private Icon GetCustomTrayIcon(string path, int size = 16)
    {
        if (string.IsNullOrWhiteSpace(path)) return SystemIcons.Application;
        return LoadIconFromFileCached(path,size) ?? SystemIcons.Application;
    }

    private bool AssignIconVariant(PlanEditRow row, string path, bool light)
    {
        if (row == null || string.IsNullOrEmpty(path) || LoadIconFromFileCached(path,32) == null) return false;
        if (light) row.Light=path; else row.Dark=path;
        return true;
    }

    private void VerifyIconVariants(Action<string,bool> check)
    {
        string folder = Path.Combine(Application.StartupPath,"Icon-test-assets");
        Directory.CreateDirectory(folder);
        string light = Path.Combine(folder,"light.png");
        string dark = Path.Combine(folder,"dark.ico");
        string darkPNG = Path.Combine(folder,"dark.png");
        string lightICO = Path.Combine(folder,"light.ico");
        string bad = Path.Combine(folder,"invalid.ico");
        using (var red = new Bitmap(32,32,PixelFormat.Format32bppArgb))
        using (var blue = new Bitmap(32,32,PixelFormat.Format32bppArgb))
        {
            using (var g=Graphics.FromImage(red)) g.FillRectangle(Brushes.Red,4,8,24,16);
            using (var g=Graphics.FromImage(blue)) g.FillRectangle(Brushes.Blue,8,4,16,24);
            red.Save(light,ImageFormat.Png); blue.Save(darkPNG,ImageFormat.Png);
            using (var a=MakeOwnedTrayIcon(red)) using (var target=File.Create(lightICO)) a.Save(target);
            using (var b=MakeOwnedTrayIcon(blue)) using (var target=File.Create(dark)) b.Save(target);
        }
        File.WriteAllText(bad,"invalid image");
        var slot = new PlanEditRow{Key='Z',Light="",Dark="",Guid=Guid.NewGuid().ToString()};
        check("Add row accepts a light PNG", AssignIconVariant(slot,light,true));
        check("Unassigned dark has a stable fallback", ReferenceEquals(GetCustomTrayIcon(slot.Dark),SystemIcons.Application));
        check("Light PNG remains when adding a dark ICO", AssignIconVariant(slot,dark,false) && slot.Light==light && slot.Dark==dark);
        using (var bitmap=GetCustomTrayIcon(slot.Light).ToBitmap())
            check("Light PNG renders red and transparent corners", bitmap.GetPixel(8,8).R > 210 && bitmap.GetPixel(0,0).A==0);
        using (var bitmap=GetCustomTrayIcon(slot.Dark).ToBitmap())
            check("Dark ICO renders blue and transparent corners", bitmap.GetPixel(8,8).B > 210 && bitmap.GetPixel(0,0).A==0);
        check("Editing only light leaves dark ICO assigned", AssignIconVariant(slot,lightICO,true) && slot.Dark==dark);
        check("Editing only dark leaves light ICO assigned", AssignIconVariant(slot,darkPNG,false) && slot.Light==lightICO);
        check("Invalid input does not erase either icon", !AssignIconVariant(slot,bad,false) && slot.Light==lightICO && slot.Dark==darkPNG);
        using (var lite = DecodePlanArtwork(slot,"Light"))
        using (var night = DecodePlanArtwork(slot,"Dark"))
            check("Preview shows distinct light ICO and dark PNG", lite != null && night != null &&
                lite.GetPixel(16,16).R>210 && night.GetPixel(16,16).B>210);
        string real = Path.Combine(Application.StartupPath,"Bolt_Dark.ico");
        using (var src = File.OpenRead(real))
        using (var frame = ReadScaledIconArtwork(src,16,0))
            check("PNG-compressed multiresolution ICO decodes", frame != null && frame.Width==16);
        GC.Collect(); GC.WaitForPendingFinalizers();
        using (var still=GetCustomTrayIcon(slot.Light).ToBitmap())
            check("Cached ICO survives stream disposal and GC", still.GetPixel(8,8).R>210);
    }
}
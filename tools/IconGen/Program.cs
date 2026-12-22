using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

// Generates the NetToolkits application icon (multi-size .ico + a 512px PNG preview).
public static class Program
{
    static GraphicsPath RoundRect(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    static Bitmap Draw(int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);
        float pad = size * 0.04f;
        var rect = new RectangleF(pad, pad, size - pad * 2, size - pad * 2);
        using (var path = RoundRect(rect, size * 0.22f))
        using (var bg = new LinearGradientBrush(rect, Color.FromArgb(0xFF, 0x12, 0x1A, 0x33), Color.FromArgb(0xFF, 0x0B, 0x3A, 0x6B), 45f))
        {
            g.FillPath(bg, path);
        }
        using (var pen = new Pen(Color.FromArgb(0xFF, 0x22, 0xD3, 0xEE), Math.Max(1.5f, size * 0.075f)))
        {
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            pen.LineJoin = LineJoin.Round;
            var pts = new PointF[]
            {
                new PointF(size * 0.14f, size * 0.62f),
                new PointF(size * 0.33f, size * 0.62f),
                new PointF(size * 0.42f, size * 0.34f),
                new PointF(size * 0.55f, size * 0.76f),
                new PointF(size * 0.64f, size * 0.52f),
                new PointF(size * 0.86f, size * 0.52f)
            };
            g.DrawLines(pen, pts);
        }
        using (var upBrush = new SolidBrush(Color.FromArgb(0xFF, 0x3D, 0xDC, 0x97)))
        {
            float cx = size * 0.74f, cy = size * 0.26f, s = size * 0.11f;
            g.FillPolygon(upBrush, new PointF[] { new PointF(cx, cy - s), new PointF(cx + s * 0.8f, cy + s * 0.3f), new PointF(cx - s * 0.8f, cy + s * 0.3f) });
        }
        if (size >= 32)
        {
            using var dot = new SolidBrush(Color.FromArgb(0xFF, 0xFF, 0xB0, 0x2E));
            g.FillEllipse(dot, size * 0.16f, size * 0.16f, size * 0.12f, size * 0.12f);
        }
        return bmp;
    }

    public static void Main(string[] args)
    {
        string outPath = args[0];
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 96, 128, 256 };
        var images = new List<byte[]>();
        foreach (var s in sizes)
        {
            using var bmp = Draw(s);
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            images.Add(ms.ToArray());
        }
        using (var fs = new FileStream(outPath, FileMode.Create))
        using (var w = new BinaryWriter(fs))
        {
            w.Write((ushort)0);
            w.Write((ushort)1);
            w.Write((ushort)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                int s = sizes[i];
                w.Write((byte)(s >= 256 ? 0 : s));
                w.Write((byte)(s >= 256 ? 0 : s));
                w.Write((byte)0);
                w.Write((byte)0);
                w.Write((ushort)1);
                w.Write((ushort)32);
                w.Write(images[i].Length);
                w.Write(offset);
                offset += images[i].Length;
            }
            foreach (var img in images) w.Write(img);
        }
        string png = Path.ChangeExtension(outPath, ".png");
        using (var bmp = Draw(512)) bmp.Save(png, ImageFormat.Png);
        Console.WriteLine("icon written: " + outPath);
    }
}

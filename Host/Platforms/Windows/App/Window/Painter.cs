using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using Orisumi.App;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct2D;
using Windows.Win32.Graphics.Direct2D.Common;
using Windows.Win32.Graphics.DirectWrite;
using Windows.Win32.Graphics.Dxgi.Common;

namespace Orisumi.Gui;

/// Direct2D and DirectWrite in the few shapes the window is made of. Lengths are 1/96 inch; edges and baselines land on
/// whole pixels, so thin lines stay sharp at every scale.
internal sealed unsafe class Painter : IDisposable
{
    /// The weight that also takes Archivo at its widest, for names and numbers.
    internal const int Wide = 800;
    /// At this weight Archivo's strokes are about as thick as those of the Chinese and Japanese beside it.
    internal const int Plain = 425;
    internal const int Bold = 600;

    private readonly string locale;
    private readonly ID2D1Factory* drawing;
    private readonly IDWriteFactory6* writing;
    private readonly IDWriteInMemoryFontFileLoader* loader;
    private readonly IDWriteFontCollection2* letters;
    private readonly IDWriteTypography* figures;
    private readonly Dictionary<(float, int), nint> formats = [];
    private readonly Dictionary<(string, float, int, float), Line> lines = [];
    private ID2D1HwndRenderTarget* target;
    private ID2D1SolidColorBrush* brush;
    private Size drawn;
    private float scale = 1;

    /// Where (0, 0) is; what is drawn moves with it.
    internal PointF Origin { get; set; }
    /// How much of everything drawn shows.
    internal float Strength { get; set; } = 1;

    private readonly record struct Line(nint Layout, float Width, float Baseline);

    internal Painter(string font, string language)
    {
        locale = language switch { "zh" => "zh-CN", "ja" => "ja-JP", _ => "en-US" };
        // Keep the host directory movable while the window is open.
        var bytes = File.ReadAllBytes(font);
        try
        {
            PInvoke.D2D1CreateFactory(D2D1_FACTORY_TYPE.D2D1_FACTORY_TYPE_SINGLE_THREADED, typeof(ID2D1Factory).GUID, null, out var made).ThrowOnFailure();
            drawing = (ID2D1Factory*)made;
            var id = typeof(IDWriteFactory6).GUID;
            fixed (IDWriteFactory6** factory = &writing)
                PInvoke.DWriteCreateFactory(DWRITE_FACTORY_TYPE.DWRITE_FACTORY_TYPE_SHARED, &id, (void**)factory).ThrowOnFailure();

            IDWriteInMemoryFontFileLoader* memory;
            writing->CreateInMemoryFontFileLoader(&memory);
            try { writing->RegisterFontFileLoader((IDWriteFontFileLoader*)memory); }
            catch { memory->Release(); throw; }
            loader = memory;
            letters = LoadFont(bytes);

            fixed (IDWriteTypography** typography = &figures) writing->CreateTypography(typography);
            // Digits of one width, so numbers don't jump as they change.
            figures->AddFontFeature(new DWRITE_FONT_FEATURE { nameTag = DWRITE_FONT_FEATURE_TAG.DWRITE_FONT_FEATURE_TAG_TABULAR_FIGURES, parameter = 1 });
        }
        catch { Dispose(); throw; }
    }

    private IDWriteFontCollection2* LoadFont(byte[] bytes)
    {
        IDWriteFontFile* file = null;
        IDWriteFontSetBuilder1* builder = null;
        IDWriteFontSet* set = null;
        try
        {
            // With no owner DirectWrite copies the bytes, so they only need pinning for this call.
            fixed (byte* data = bytes)
                loader->CreateInMemoryFontFileReference((IDWriteFactory*)writing, data, (uint)bytes.Length, null, &file);
            writing->CreateFontSetBuilder(&builder);
            builder->AddFontFile(file);
            builder->CreateFontSet(&set);
            IDWriteFontCollection2* collection;
            writing->CreateFontCollectionFromFontSet(set, DWRITE_FONT_FAMILY_MODEL.DWRITE_FONT_FAMILY_MODEL_TYPOGRAPHIC, &collection);
            return collection;
        }
        finally
        {
            if (set is not null) set->Release();
            if (builder is not null) builder->Release();
            if (file is not null) file->Release();
        }
    }

    /// False when the graphics device went away: draw again.
    internal bool Draw(nint window, Size pixels, float scale, Action<SizeF> page)
    {
        try
        {
            Frame(window, pixels, scale, page);
            return true;
        }
        // The driver was updated or reset. Any call can be the one that finds out.
        catch (COMException gone) when ((uint)gone.HResult is 0x8899000C /* D2DERR_RECREATE_TARGET */
            or 0x887A0005 or 0x887A0006 or 0x887A0007 /* DXGI_ERROR_DEVICE_REMOVED, _HUNG and _RESET */)
        {
            Lose();
            return false;
        }
    }

    private void Frame(nint window, Size pixels, float scale, Action<SizeF> page)
    {
        var size = new D2D_SIZE_U { width = (uint)pixels.Width, height = (uint)pixels.Height };
        if (target is null)
        {
            var type = new D2D1_RENDER_TARGET_PROPERTIES
            {
                type = Target,
                pixelFormat = new() { format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM, alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_IGNORE },
            };
            var place = new D2D1_HWND_RENDER_TARGET_PROPERTIES { hwnd = new(window), pixelSize = size };
            fixed (ID2D1HwndRenderTarget** made = &target) drawing->CreateHwndRenderTarget(&type, &place, made);
            var white = Color(Paint.White);
            fixed (ID2D1SolidColorBrush** made = &brush) target->CreateSolidColorBrush(&white, null, made);
        }
        else if (pixels != drawn) target->Resize(&size);
        drawn = pixels;
        this.scale = scale;
        target->SetDpi(96 * scale, 96 * scale);
        // What was written before and isn't any more adds up slowly: times change every minute.
        if (lines.Count > 500) Forget();
        target->BeginDraw();
        (Origin, Strength) = (default, 1);
        HRESULT ended;
        try { page(new(pixels.Width / scale, pixels.Height / scale)); }
        finally { ended = target->EndDraw(null, null); }
        ended.ThrowOnFailure();
    }

    private const D2D1_RENDER_TARGET_TYPE Target = D2D1_RENDER_TARGET_TYPE.D2D1_RENDER_TARGET_TYPE_DEFAULT;

    // Shapes

    internal void Fill(RectangleF area, Paint paint)
    {
        var (left, top) = (X(area.X), Y(area.Y));
        // Never less than a pixel, and thin things equally thick wherever they stand.
        var box = new D2D_RECT_F
        {
            left = left, top = top,
            right = area.Width < 4 ? left + Whole(area.Width) : X(area.Right), bottom = area.Height < 4 ? top + Whole(area.Height) : Y(area.Bottom),
        };
        target->FillRectangle(&box, Ink(paint));
    }

    internal void Fill(float x, float y, float width, float height, Paint paint) => Fill(new(x, y, width, height), paint);

    /// A thin dark line with a light one right beside it.
    internal void Rib(float x, float y, float height, Paint dark, Paint light)
    {
        Fill(x, y, 1, height, dark);
        Fill(X(x) - Origin.X + Whole(1), y, 1, height, light);
    }

    /// The inner edge of an area, dashed where there is nothing solid to show.
    internal void Frame(RectangleF area, Paint paint, float thick = 1, bool dashed = false)
    {
        if (!dashed)
        {
            Fill(area.X, area.Y, area.Width, thick, paint);
            Fill(area.X, area.Bottom - thick, area.Width, thick, paint);
            Fill(area.X, area.Y + thick, thick, area.Height - 2 * thick, paint);
            Fill(area.Right - thick, area.Y + thick, thick, area.Height - 2 * thick, paint);
            return;
        }
        for (var x = area.X; x < area.Right; x += 7)
            foreach (var y in new[] { area.Y, area.Bottom - thick }) Fill(x, y, Math.Min(3.99f, area.Right - x), thick, paint);
        for (var y = area.Y; y < area.Bottom; y += 7)
            foreach (var x in new[] { area.X, area.Right - thick }) Fill(x, y, thick, Math.Min(3.99f, area.Bottom - y), paint);
    }

    internal void Shape(Paint paint, params ReadOnlySpan<Vector2> points)
    {
        ID2D1PathGeometry* path;
        drawing->CreatePathGeometry(&path);
        ID2D1GeometrySink* sink;
        path->Open(&sink);
        sink->BeginFigure(At(points[0]), D2D1_FIGURE_BEGIN.D2D1_FIGURE_BEGIN_FILLED);
        foreach (var point in points[1..]) sink->AddLine(At(point));
        sink->EndFigure(D2D1_FIGURE_END.D2D1_FIGURE_END_CLOSED);
        sink->Close();
        sink->Release();
        target->FillGeometry((ID2D1Geometry*)path, Ink(paint), null);
        path->Release();
    }

    internal void Rule(Vector2 from, Vector2 to, float thick, Paint paint) => target->DrawLine(At(from), At(to), Ink(paint), thick, null);

    internal void Hatch(RectangleF area, Paint paint, float step)
    {
        Clip(area, () =>
        {
            for (var x = area.X - area.Height; x < area.Right; x += step) Rule(new(x, area.Bottom), new(x + area.Height, area.Y), 1.5f, paint);
        });
    }

    internal void Clip(RectangleF area, Action draw)
    {
        var box = new D2D_RECT_F { left = X(area.X), top = Y(area.Y), right = X(area.Right), bottom = Y(area.Bottom) };
        target->PushAxisAlignedClip(&box, D2D1_ANTIALIAS_MODE.D2D1_ANTIALIAS_MODE_ALIASED);
        draw();
        target->PopAxisAlignedClip();
    }

    /// From one paint to another, `ends` along the line.
    internal void Slope(SizeF area, Paint near, Paint far, Vector2 from, Vector2 to, float ends)
    {
        var stops = stackalloc D2D1_GRADIENT_STOP[] { new() { position = 0, color = Color(far) }, new() { position = ends, color = Color(near) } };
        ID2D1GradientStopCollection* all;
        target->CreateGradientStopCollection(stops, 2, D2D1_GAMMA.D2D1_GAMMA_2_2, D2D1_EXTEND_MODE.D2D1_EXTEND_MODE_CLAMP, &all);
        var line = new D2D1_LINEAR_GRADIENT_BRUSH_PROPERTIES { startPoint = new() { x = from.X, y = from.Y }, endPoint = new() { x = to.X, y = to.Y } };
        ID2D1LinearGradientBrush* slope;
        target->CreateLinearGradientBrush(&line, null, all, &slope);
        var box = new D2D_RECT_F { right = area.Width, bottom = area.Height };
        target->FillRectangle(&box, (ID2D1Brush*)slope);
        slope->Release();
        all->Release();
    }

    // Words

    internal float Width(string words, float size, int weight = Plain) => Lay(words, size, weight, 0).Width;

    /// Writes one line on a baseline and returns its width. What doesn't fit into `room` ends in "…".
    internal float Write(string words, float x, float baseline, float size, Paint paint, int weight = Plain, float room = 0)
    {
        var line = Lay(words, size, weight, room);
        var from = new D2D_POINT_2F { x = X(x), y = Y(baseline) - line.Baseline };
        target->DrawTextLayout(from, (IDWriteTextLayout*)line.Layout, Ink(paint), D2D1_DRAW_TEXT_OPTIONS.D2D1_DRAW_TEXT_OPTIONS_NONE);
        return line.Width;
    }

    /// Writes words in as many lines as they take and returns their height.
    internal float Paragraph(string words, float x, float top, float size, Paint paint, float room, int weight = Plain)
    {
        IDWriteTextLayout* layout;
        fixed (char* text = words) writing->CreateTextLayout(text, (uint)words.Length, Format(size, weight), room, 1000, &layout);
        layout->SetWordWrapping(DWRITE_WORD_WRAPPING.DWRITE_WORD_WRAPPING_EMERGENCY_BREAK);
        DWRITE_TEXT_METRICS metrics;
        layout->GetMetrics(&metrics);
        target->DrawTextLayout(new() { x = X(x), y = Y(top) }, layout, Ink(paint), D2D1_DRAW_TEXT_OPTIONS.D2D1_DRAW_TEXT_OPTIONS_NONE);
        layout->Release();
        return metrics.height;
    }

    private Line Lay(string words, float size, int weight, float room)
    {
        if (lines.TryGetValue((words, size, weight, room), out var line)) return line;
        IDWriteTextLayout* layout;
        fixed (char* text = words) writing->CreateTextLayout(text, (uint)words.Length, Format(size, weight), 4000, 400, &layout);
        var all = new DWRITE_TEXT_RANGE { length = (uint)words.Length };
        layout->SetTypography(figures, all);
        if (weight == Wide)
        {
            IDWriteTextLayout1* spaced;
            var id = typeof(IDWriteTextLayout1).GUID;
            layout->QueryInterface(&id, (void**)&spaced).ThrowOnFailure();
            spaced->SetCharacterSpacing(0, -0.02f * size, 0, all);
            spaced->Release();
        }
        // The system's Chinese font has nothing between regular and bold, and takes regular for this weight.
        if (weight == Bold && locale == "zh-CN")
        {
            IDWriteTextLayout4* heavier;
            var id = typeof(IDWriteTextLayout4).GUID;
            layout->QueryInterface(&id, (void**)&heavier).ThrowOnFailure();
            var axis = new DWRITE_FONT_AXIS_VALUE { axisTag = DWRITE_FONT_AXIS_TAG.DWRITE_FONT_AXIS_TAG_WEIGHT, value = 700 };
            for (var at = 0; at < words.Length; at++)
                if (words[at] >= '\u2e80') heavier->SetFontAxisValues(&axis, 1, new DWRITE_TEXT_RANGE { startPosition = (uint)at, length = 1 });
            heavier->Release();
        }
        DWRITE_TEXT_METRICS metrics;
        layout->GetMetrics(&metrics);
        if (room > 0 && metrics.widthIncludingTrailingWhitespace > room)
        {
            IDWriteInlineObject* dots;
            writing->CreateEllipsisTrimmingSign(Format(size, weight), &dots);
            var trimming = new DWRITE_TRIMMING { granularity = DWRITE_TRIMMING_GRANULARITY.DWRITE_TRIMMING_GRANULARITY_CHARACTER };
            layout->SetTrimming(&trimming, dots);
            layout->SetMaxWidth(room);
            dots->Release();
            layout->GetMetrics(&metrics);
        }
        DWRITE_LINE_METRICS first;
        uint count;
        layout->GetLineMetrics(&first, 1, &count);
        return lines[(words, size, weight, room)] = new((nint)layout, metrics.widthIncludingTrailingWhitespace, first.baseline);
    }

    private IDWriteTextFormat* Format(float size, int weight)
    {
        if (formats.TryGetValue((size, weight), out var known)) return (IDWriteTextFormat*)known;
        var axes = stackalloc DWRITE_FONT_AXIS_VALUE[]
        {
            new() { axisTag = DWRITE_FONT_AXIS_TAG.DWRITE_FONT_AXIS_TAG_WEIGHT, value = weight },
            new() { axisTag = DWRITE_FONT_AXIS_TAG.DWRITE_FONT_AXIS_TAG_WIDTH, value = weight == Wide ? 125 : 100 },
        };
        IDWriteTextFormat3* format;
        // Archivo has no Chinese or Japanese. The system's fonts for the locale fill in: the same characters are drawn differently in the two.
        fixed (char* family = "Archivo SemiBold", language = locale)
            writing->CreateTextFormat(family, (IDWriteFontCollection*)letters, axes, 2, size, language, &format);
        format->SetWordWrapping(DWRITE_WORD_WRAPPING.DWRITE_WORD_WRAPPING_NO_WRAP);
        formats[(size, weight)] = (nint)format;
        return (IDWriteTextFormat*)format;
    }

    // Pixels

    private float X(float x) => MathF.Round((x + Origin.X) * scale) / scale;
    private float Y(float y) => MathF.Round((y + Origin.Y) * scale) / scale;
    private float Whole(float length) => Math.Max(1, MathF.Round(length * scale)) / scale;
    private D2D_POINT_2F At(Vector2 point) => new() { x = X(point.X), y = Y(point.Y) };

    private static D2D1_COLOR_F Color(Paint paint) => new() { r = paint.Red, g = paint.Green, b = paint.Blue, a = paint.Alpha };
    private ID2D1Brush* Ink(Paint paint)
    {
        var color = Color(paint.Faded(Strength));
        brush->SetColor(&color);
        return (ID2D1Brush*)brush;
    }

    private void Lose()
    {
        if (brush is not null) brush->Release();
        if (target is not null) target->Release();
        brush = null;
        target = null;
    }

    private void Forget()
    {
        foreach (var line in lines.Values) ((IDWriteTextLayout*)line.Layout)->Release();
        lines.Clear();
    }

    public void Dispose()
    {
        Lose();
        Forget();
        foreach (var format in formats.Values) ((IDWriteTextFormat*)format)->Release();
        if (figures is not null) figures->Release();
        if (letters is not null) letters->Release();
        if (loader is not null)
        {
            writing->UnregisterFontFileLoader((IDWriteFontFileLoader*)loader);
            loader->Release();
        }
        if (writing is not null) writing->Release();
        if (drawing is not null) drawing->Release();
    }
}

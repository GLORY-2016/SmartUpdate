using System.Windows;
using System.Windows.Media;

namespace SmartUpdate.Gui;

// All dashboard artwork is resolution-independent. Only the sweep rotates while scanning.
public sealed class SignalField : FrameworkElement
{
    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h)));
        var halo = new RadialGradientBrush(Color.FromArgb(125, 9, 85, 187), Color.FromArgb(0, 9, 85, 187));
        dc.DrawEllipse(halo, null, new(w * .5, h * .51), w * .51, h * .54);
        for (int k = 0; k < 38; k++)
        {
            double t = k / 37d;
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                ctx.BeginFigure(new Point(-1, h * (.64 - .34 * t)), false, false);
                ctx.BezierTo(new(w * .14, h * (.27 + .65 * t)), new(w * .28, h * (.8 - .57 * t)),
                    new(w * .5, h * (.51 + .04 * t)), true, true);
                ctx.BezierTo(new(w * .74, h * (.27 + .6 * t)), new(w * .82, h * (.86 - .74 * t)),
                    new(w+1, h * (.38 + .27 * t)), true, true);
            }
            var brush = new LinearGradientBrush { StartPoint = new(0, .5), EndPoint = new(1, .5) };
            byte a = (byte)(48 + 67 * Math.Pow(Math.Abs(2 * t - 1), 2));
            brush.GradientStops.Add(new(Color.FromArgb(14, 43, 97, 241), 0));
            brush.GradientStops.Add(new(Color.FromArgb(a, 42, 135, 246), .17));
            brush.GradientStops.Add(new(Color.FromArgb(50, 50, 206, 253), .46));
            brush.GradientStops.Add(new(Color.FromArgb(a, 33, 164, 248), .77));
            brush.GradientStops.Add(new(Color.FromArgb(16, 70, 86, 221), 1));
            dc.DrawGeometry(null, new Pen(brush, .85), geometry);
        }
        dc.Pop();
    }
}

public sealed class ScanDial : FrameworkElement
{
    private static SolidColorBrush Ink(string value) => new((Color)ColorConverter.ConvertFromString(value));
    private static Point Polar(double angle, double radius) =>
        new(160 + radius * Math.Cos(angle), 160 + radius * Math.Sin(angle));

    protected override void OnRender(DrawingContext dc)
    {
        var center = new Point(160, 160);
        void Ring(double radius, Brush? fill, string line, double width = 1) =>
            dc.DrawEllipse(fill, new Pen(Ink(line), width), center, radius, radius);
        dc.PushTransform(new ScaleTransform(ActualWidth / 320, ActualHeight / 320));
        var glow = new RadialGradientBrush();
        glow.GradientStops.Add(new(Ink("#0077F9").Color, 0));
        glow.GradientStops.Add(new(Ink("#A50083FF").Color, .65));
        glow.GradientStops.Add(new(Ink("#001784FF").Color, 1));
        dc.DrawEllipse(glow, null, center, 160, 160);
        Ring(146, Ink("#440A172D"), "#28428DDF");
        Ring(137, Ink("#AE081D3C"), "#403689DB");
        var major = new Pen(Ink("#8BD1FF"), 2);
        var minor = new Pen(Ink("#865899DA"), 1.15);
        for (int i = 0; i < 120; i++)
        {
            var angle = i * Math.PI / 60;
            dc.DrawLine(i % 10 == 0 ? major : minor, Polar(angle, 132),
                Polar(angle, i % 10 == 0 ? 122 : 127));
        }
        Ring(116, Ink("#091F41"), "#18BEFA", 2);
        Ring(110, Ink("#0D3C79"), "#298BE9", 1);
        var core = new RadialGradientBrush { GradientOrigin = new(.36, .08), Center = new(.5, .5), RadiusX = .7, RadiusY = .76 };
        core.GradientStops.Add(new(Ink("#24BAFF").Color, 0));
        core.GradientStops.Add(new(Ink("#107EFA").Color, .53));
        core.GradientStops.Add(new(Ink("#1147D4").Color, 1));
        Ring(103, core, "#6ACBFF", 1.5);
        Ring(99, null, "#30ACDCFF");
        dc.Pop();
    }
}

public sealed class AppMark : FrameworkElement
{
    protected override void OnRender(DrawingContext dc)
    {
        dc.PushTransform(new ScaleTransform(ActualWidth / 40, ActualHeight / 40));
        var fill = new LinearGradientBrush(Color.FromRgb(43, 220, 255), Color.FromRgb(30, 87, 255), 65);
        dc.DrawGeometry(fill, null, Geometry.Parse("M20 1 L36 7 Q38 8 38 11 L37 20 Q35 32 20 39 Q5 32 3 20 L2 11 Q2 8 4 7Z"));
        dc.DrawGeometry(Brushes.White, null, Geometry.Parse("M23 6 L9.5 22 H18 L16.2 33 L30.5 16.5 H22Z"));
        dc.Pop();
    }
}

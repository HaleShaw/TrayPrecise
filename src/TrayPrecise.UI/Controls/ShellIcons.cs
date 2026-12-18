using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace TrayPrecise.UI.Controls;

/// <summary>
/// Vector artwork for the Windows shell icons (volume, battery, network,
/// bluetooth, clock).
///
/// Why not capture them from the screen? The shell icons all belong to
/// explorer.exe, and several of them share the same notification-area id,
/// so Shell_NotifyIconGetRect resolves them to the first registered one and
/// reports the whole strip instead of a single icon. Drawing them keeps the
/// table readable on every machine, on every scale factor, and never shows
/// the explorer.exe folder icon by mistake.
/// </summary>
internal static class ShellIcons
{
    /// <summary>Creates the vector icon for a shell icon name.</summary>
    public static FrameworkElement Create(string name, double size, Brush brush)
    {
        var grid = new Grid
        {
            Width = size,
            Height = size,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        switch (name)
        {
            case "音量": AddVolume(grid, size, brush); break;
            case "电池": AddBattery(grid, size, brush); break;
            case "网络": AddNetwork(grid, size, brush); break;
            case "蓝牙": AddBluetooth(grid, size, brush); break;
            case "时钟": AddClock(grid, size, brush); break;
            default: AddGeneric(grid, size, brush); break;
        }

        return grid;
    }

    private static void AddVolume(Grid grid, double s, Brush brush)
    {
        // Speaker body.
        grid.Children.Add(Shape(Geometry.Parse(
            "M 2.0,7.4 L 5.2,7.4 L 9.2,3.8 L 9.2,16.2 L 5.2,12.6 L 2.0,12.6 Z"), brush));
        // Two sound waves.
        grid.Children.Add(Shape(Geometry.Parse(
            "M 11.4,6.4 C 12.6,8.0 12.6,12.0 11.4,13.6 L 12.6,15.0 C 14.4,12.9 14.4,7.1 12.6,5.0 Z"), brush));
        grid.Children.Add(Shape(Geometry.Parse(
            "M 13.6,3.2 C 15.6,5.8 15.6,14.2 13.6,16.8 L 14.8,18.2 C 17.4,15.0 17.4,5.0 14.8,1.8 Z"), brush));
    }

    private static void AddBattery(Grid grid, double s, Brush brush)
    {
        // Body.
        grid.Children.Add(Shape(Geometry.Parse(
            "M 2.0,6.0 L 15.0,6.0 L 15.0,14.0 L 2.0,14.0 Z"), brush));
        // Nub.
        grid.Children.Add(Shape(Geometry.Parse(
            "M 15.8,8.4 L 17.4,8.4 L 17.4,11.6 L 15.8,11.6 Z"), brush));
        // Charge level, drawn as an outlined bar.
        grid.Children.Add(new Rectangle
        {
            Width = 6.4, Height = 4.4,
            Stroke = brush, StrokeThickness = 1.2,
            Fill = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(3.6, 0, 0, 0),
        });
    }

    private static void AddNetwork(Grid grid, double s, Brush brush)
    {
        // Wi-Fi: a dot plus two arcs, drawn as stroked paths so the shape
        // reads clearly at 22 px.
        grid.Children.Add(new Ellipse
        {
            Width = 2.6, Height = 2.6, Fill = brush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 1.5),
        });
        grid.Children.Add(Stroked(
            "M 3.4,11.2 A 8.2,8.2 0 0 1 14.6,11.2", brush, 1.7));
        grid.Children.Add(Stroked(
            "M 5.9,14.2 A 4.7,4.7 0 0 1 12.1,14.2", brush, 1.7));
    }

    private static Path Stroked(string path, Brush brush, double thickness) => new()
    {
        Data = Geometry.Parse(path),
        Stroke = brush,
        StrokeThickness = thickness,
        StrokeStartLineCap = PenLineCap.Round,
        StrokeEndLineCap = PenLineCap.Round,
        Fill = Brushes.Transparent,
        Stretch = Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static void AddBluetooth(Grid grid, double s, Brush brush)
    {
        // The classic Bluetooth rune: a vertical bar with two crossing strokes.
        grid.Children.Add(Shape(Geometry.Parse(
            "M 8.6,1.6 L 13.4,5.6 L 4.6,12.8 L 4.6,7.2 L 13.4,14.4 L 8.6,18.4 Z"), brush));
    }

    private static void AddClock(Grid grid, double s, Brush brush)
    {
        grid.Children.Add(new Ellipse
        {
            Width = s * 0.78,
            Height = s * 0.78,
            Stroke = brush,
            StrokeThickness = 1.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });
        grid.Children.Add(Shape(Geometry.Parse(
            "M 8.4,4.4 L 9.7,4.4 L 9.7,9.0 L 12.6,10.8 L 11.8,11.9 L 8.4,9.6 Z"), brush));
    }

    private static void AddGeneric(Grid grid, double s, Brush brush)
    {
        grid.Children.Add(new Ellipse
        {
            Width = s * 0.7,
            Height = s * 0.7,
            Fill = brush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });
    }

    private static Path Shape(Geometry geometry, Brush brush) => new()
    {
        Data = geometry,
        Fill = brush,
        Stretch = Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };
}

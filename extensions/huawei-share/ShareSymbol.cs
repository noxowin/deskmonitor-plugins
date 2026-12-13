using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Windows.Media;
using System.Xml.Linq;
using MonitorPlugin;

namespace HuaweiSharePlugin
{
    internal static class ShareSymbol
    {
        internal static readonly SymbolLayer[] Layers = Load();

        private static SymbolLayer[] Load()
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("DeskMonitor.HuaweiShare.Radio.svg"))
            {
                XNamespace svg = "http://www.w3.org/2000/svg";
                return XDocument.Load(stream).Descendants(svg + "path").Select(path =>
                {
                    string fill = (string)path.Attribute("fill");
                    return new SymbolLayer
                    {
                        Path = (string)path.Attribute("d"),
                        Opacity = double.Parse(fill.Substring(fill.LastIndexOf(',') + 1).TrimEnd(')'), CultureInfo.InvariantCulture),
                    };
                }).ToArray();
            }
        }

        internal static ImageSource WindowImage()
        {
            var drawings = new DrawingGroup();
            foreach (var layer in Layers)
            {
                var brush = new SolidColorBrush(Color.FromArgb((byte)(255 * layer.Opacity), 0, 102, 204));
                drawings.Children.Add(new GeometryDrawing(brush, null, Geometry.Parse(layer.Path)));
            }
            var image = new DrawingImage(drawings);
            image.Freeze();
            return image;
        }
    }
}

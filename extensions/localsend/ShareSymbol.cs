using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using MonitorPlugin;

namespace LocalSendPlugin
{
    internal static class ShareSymbol
    {
        private const string VectorResource = "DeskMonitor.LocalSend.Taskbar.svg";
        private const string ImageResource = "DeskMonitor.LocalSend.Official.png";

        internal static readonly SymbolLayer[] Layers = Load();

        private static SymbolLayer[] Load()
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(VectorResource))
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
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ImageResource))
            {
                var logo = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                logo.Freeze();
                return logo;
            }
        }
    }
}

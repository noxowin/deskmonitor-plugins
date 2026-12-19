using System;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace LocalSendPlugin
{
    internal static class BundledTransport
    {
        internal const string Python = @"python\python.exe";
        internal const string Bridge = @"localsend\bridge.py";
        private const string RuntimeResource = "DeskMonitor.LocalSend.Runtime.zip";
        private const string BridgeResource = "DeskMonitor.LocalSend.Bridge.py";

        public static string Resolve(string dataDirectory)
        {
            var assembly = Assembly.GetExecutingAssembly();
            using (var archive = assembly.GetManifestResourceStream(RuntimeResource)
                ?? throw new InvalidDataException("插件包缺少 LocalSend 运行环境。"))
            using (var bridge = assembly.GetManifestResourceStream(BridgeResource)
                ?? throw new InvalidDataException("插件包缺少 LocalSend 传输程序。"))
            {
                // These two inputs are compiled independently. A bridge-only change
                // must produce a different runtime directory even if Python is unchanged.
                string bridgeHash = Digest(bridge);
                string cache = Path.Combine(dataDirectory, "transport");
                string destination;
                using (var key = new MemoryStream(Encoding.ASCII.GetBytes(Digest(archive) + bridgeHash)))
                    destination = Path.Combine(cache, Digest(key));
                if (IsReady(destination, bridgeHash)) return destination;

                Directory.CreateDirectory(cache);
                string staged = Path.Combine(cache, "setup-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(staged);
                try
                {
                    archive.Position = 0;
                    using (var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true))
                        zip.ExtractToDirectory(staged);

                    string extracted = Path.Combine(staged, "localsend-runtime");
                    string bridgeFile = Path.Combine(extracted, Bridge);
                    Directory.CreateDirectory(Path.GetDirectoryName(bridgeFile));
                    bridge.Position = 0;
                    using (var target = File.Create(bridgeFile)) bridge.CopyTo(target);
                    if (!IsReady(extracted, bridgeHash)) throw new InvalidDataException("LocalSend 运行环境不完整。");
                    if (IsReady(destination, bridgeHash)) return destination;
                    if (Directory.Exists(destination))
                        Directory.Move(destination, Path.Combine(staged, "incomplete"));
                    try { Directory.Move(extracted, destination); }
                    catch (IOException) when (IsReady(destination, bridgeHash)) { }
                    return destination;
                }
                finally { Directory.Delete(staged, recursive: true); }
            }
        }

        private static string Digest(Stream stream)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
        }

        private static bool IsReady(string root, string bridgeHash)
        {
            string bridgeFile = Path.Combine(root, Bridge);
            if (!File.Exists(Path.Combine(root, Python)) || !File.Exists(bridgeFile)) return false;
            try
            {
                using (var bridge = File.OpenRead(bridgeFile))
                    return StringComparer.Ordinal.Equals(Digest(bridge), bridgeHash);
            }
            catch (IOException) { return false; }
        }
    }
}

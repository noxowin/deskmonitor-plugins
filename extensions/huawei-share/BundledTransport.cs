using System;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;

namespace HuaweiSharePlugin
{
    internal static class BundledTransport
    {
        internal const string Python = @"python\python.exe";
        internal const string Bridge = @"huaweishare\huaweishare-bridge.py";
        private const string Resource = "DeskMonitor.HuaweiShare.Runtime.zip";

        public static string Resolve(string dataDirectory)
        {
            using (var archive = Assembly.GetExecutingAssembly().GetManifestResourceStream(Resource)
                ?? throw new InvalidDataException("插件包缺少华为分享传输组件。"))
            {
                string cache = Path.Combine(dataDirectory, "transport");
                string fingerprint;
                using (var sha = SHA256.Create())
                    fingerprint = BitConverter.ToString(sha.ComputeHash(archive)).Replace("-", "");
                string destination = Path.Combine(cache, fingerprint);
                if (IsReady(destination)) return destination;

                Directory.CreateDirectory(cache);
                string staged = Path.Combine(cache, "setup-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(staged);
                try
                {
                    archive.Position = 0;
                    using (var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true))
                        zip.ExtractToDirectory(staged);
                    string extracted = Path.Combine(staged, "huawei-share-runtime");
                    if (!IsReady(extracted)) throw new InvalidDataException("插件内置的传输组件不完整。");
                    if (IsReady(destination)) return destination;
                    if (Directory.Exists(destination))
                        Directory.Move(destination, Path.Combine(staged, "incomplete"));
                    try { Directory.Move(extracted, destination); }
                    catch (IOException) when (IsReady(destination)) { }
                    return destination;
                }
                finally { Directory.Delete(staged, recursive: true); }
            }
        }

        private static bool IsReady(string root) =>
            File.Exists(Path.Combine(root, Python)) && File.Exists(Path.Combine(root, Bridge));
    }
}

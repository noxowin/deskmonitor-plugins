using System;
using System.IO;
using System.Text;

namespace HuaweiSharePlugin
{
    internal static class ReceiveFolderPreference
    {
        private static string FilePath => Path.Combine(Program.DataDirectory, "receive-folder.txt");

        public static string Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    string path = File.ReadAllText(FilePath, Encoding.UTF8);
                    if (!string.IsNullOrWhiteSpace(path) && Path.IsPathRooted(path)) return Path.GetFullPath(path);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException) { }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Huawei Share");
        }

        public static void Save(string path)
        {
            Directory.CreateDirectory(Program.DataDirectory);
            string pending = FilePath + ".tmp";
            File.WriteAllText(pending, Path.GetFullPath(path), new UTF8Encoding(false));
            if (File.Exists(FilePath)) File.Replace(pending, FilePath, null);
            else File.Move(pending, FilePath);
        }
    }
}

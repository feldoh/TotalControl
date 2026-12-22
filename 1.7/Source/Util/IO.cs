using System.Collections.Generic;
using System.IO;
using System.Xml;
using Verse;

namespace FactionLoadout.Util
{
    [HotSwappable]
    public static class IO
    {
        // Root element name used by all Total Control data files (see SaveToFile/LoadFromFile).
        public const string RootElementName = "FactionEditData";

        public static string SaveDataPath => Path.Combine(GenFilePaths.ConfigFolderPath, "TotalControlData");

        public static bool DeleteFile(string filePath)
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
                return true;
            }
            return false;
        }

        public static void SaveToFile(IExposable item, string filePath)
        {
            var info = new FileInfo(filePath);
            if (!info.Directory.Exists)
                info.Directory.Create();

            Scribe.saver.InitSaving(filePath, RootElementName);

            item.ExposeData();

            Scribe.saver.FinalizeSaving();
        }

        public static void LoadFromFile(IExposable item, string filePath)
        {
            Scribe.loader.InitLoading(filePath);

            Scribe.loader.EnterNode(RootElementName);
            item.ExposeData();

            Scribe.loader.FinalizeLoading();
        }

        // Cheaply reads only the root element name of an XML file, without parsing the whole document.
        // Returns null if the file could not be read as XML.
        public static string GetXmlRootName(string filePath)
        {
            try
            {
                using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
                while (reader.Read())
                {
                    if (reader.NodeType == XmlNodeType.Element)
                        return reader.Name;
                }
            }
            catch
            {
                return null;
            }
            return null;
        }

        public static IEnumerable<FileInfo> ListXmlFiles(string directory)
        {
            var dir = new DirectoryInfo(directory);
            if (!dir.Exists)
                yield break;

            foreach (var file in dir.EnumerateFiles("*.xml", SearchOption.TopDirectoryOnly))
            {
                yield return file;
            }
        }
    }
}

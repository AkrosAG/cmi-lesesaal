using Serilog;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace CMI.Engine.PackageMetadata.Systems.Rosetta.Schema
{
    public static class MetsExtention
    {
        public static MdSecTypeMdWrapXmlData Wrapper(this Mets mets)
        {
          return mets.DmdSec[0].MdWrap.Item as MdSecTypeMdWrapXmlData;
        }

        public static IDictionary<string, string> GetMetaData(this Mets mets)
        {
            var wrapper = mets.DmdSec[0].MdWrap.Item as MdSecTypeMdWrapXmlData;
            return wrapper?.Any[0].ChildNodes.OfType<XmlElement>()
                .ToDictionary(n => Regex.Replace(n.Name, @"^.+:", string.Empty), n => n.InnerText);
        }

        public static DivType GetTableOfContent(this Mets mets)
        {
            DivType divType = null;
            var structMapTypes = mets.StructMap;
            Predicate<StructMapType> modifiedMaster = (StructMapType m) =>
            {
                return Regex.IsMatch(m.Div.LABEL.ToUpper(), "MODIFIED[\\s-_]+MASTER");
            };
            Predicate<StructMapType> preservationMaster = (StructMapType m) =>
            {
                return Regex.IsMatch(m.Div.LABEL.ToUpper(), "PRESERVATION[\\s-_]+MASTER");
            };
            if (structMapTypes != null && structMapTypes.Any())
            {
                divType = structMapTypes.Find(modifiedMaster)?.Div ?? structMapTypes.Find(preservationMaster)?.Div;
            }
            return divType;
        }

        public static DivType GetMasterNode(this Mets mets)
        {
            DivType master = null;
            Predicate<StructMapType> modifiedMaster = (StructMapType m) =>
            {
                return Regex.IsMatch(m.Div.LABEL.ToUpper(), "MODIFIED[\\s-_]+MASTER");
            };
            Predicate<StructMapType> preservationMaster = (StructMapType m) =>
            {
                return Regex.IsMatch(m.Div.LABEL.ToUpper(), "PRESERVATION[\\s-_]+MASTER");
            };
            // --------------------------------------------------------------------------------------------------
            // Für jede Repräsentation gibt es eine Struct Map. 
            // Repräsentationen können z.B. sein
            // - Preservation Master
            // - Modified Master
            // - Derivative Copy
            // Und für jede Repräsentation kann es eine Logische und eine Physische Struct Map geben.
            // Uns interessiert die Struktur und Dateien des Modified Masters. Ist dieser nicht vorhanden,
            // dann verwenden wir den Preservation Master, der immer vorhanden ist.
            // Ebenso suchen wir zuerst nach den "LOGICAL" StructMaps und erst danach nach den "LOGICAL"
            // --------------------------------------------------------------------------------------------------

            // Gibt es logische Struct Maps?
            var entryStruct = mets.StructMap.Where(s => s.TYPE.Equals("LOGICAL", StringComparison.InvariantCultureIgnoreCase)).ToList();
            
            // Gibt es keine logische Struct Maps (müsste es neu immer geben), kehren wir zur physischen zurück
            if (entryStruct != null && entryStruct.Any())
            {
                // Jetzt holen wir den Modified oder wenn nicht vorhanden den Preservation Master
                master = entryStruct.Find(modifiedMaster)?.Div ?? entryStruct.Find(preservationMaster)?.Div;
            }
            else
            {
                entryStruct = mets.StructMap.Where(s => s.TYPE.Equals("PHYSICAL", StringComparison.InvariantCultureIgnoreCase)).ToList();
                // Jetzt holen wir den Modified oder wenn nicht vorhanden den Preservation Master
                master = entryStruct.Find(modifiedMaster)?.Div ?? entryStruct.Find(preservationMaster)?.Div;
            }

            return master ?? throw new KeyNotFoundException("Master node could not be found");
        }



        public static StructMapType GetFolderNode(List<StructMapType> structMapTypes)
        {
            // --------------------------------------------------------------------------------------------------
            // Für jede Repräsentation gibt es eine Struct Map. 
            // Repräsentationen können z.B. sein
            // - Preservation Master
            // - Modified Master
            // - Derivative Copy
            // Und für jede Repräsentation kann es eine Logische und eine Physische Struct Map geben.
            // Uns interessiert die Struktur und Dateien des Modified Masters. Ist dieser nicht vorhanden,
            // dann verwenden wir den Preservation Master, der immer vorhanden ist.
            // Ebenso suchen wir zuerst nach den "LOGICAL" StructMaps und erst danach nach den "LOGICAL"
            // --------------------------------------------------------------------------------------------------
            Predicate<StructMapType> modifiedMaster = (StructMapType m) =>
            {
                return Regex.IsMatch(m.Div.LABEL.ToUpper(), "MODIFIED[\\s-_]+MASTER");
            };
            Predicate<StructMapType> preservationMaster = (StructMapType m) =>
            {
                return Regex.IsMatch(m.Div.LABEL.ToUpper(), "PRESERVATION[\\s-_]+MASTER");
            };
            // Gibt es logische Struct Maps?
            var entryStruct = structMapTypes.Where(s => s.TYPE.Equals("LOGICAL", StringComparison.InvariantCultureIgnoreCase)).ToList();

            // Gibt es keine logische Struct Maps (müsste es neu immer geben), kehren wir zur physischen zurück
            StructMapType folderNode = null;
            if (entryStruct != null && entryStruct.Any())
            {
               // Beim Folder bisher kam bisher nie vor
                folderNode = entryStruct.Find(modifiedMaster) ?? entryStruct.Find(preservationMaster);
            }
            else
            {
                entryStruct = structMapTypes.Where(s => s.TYPE.Equals("PHYSICAL", StringComparison.InvariantCultureIgnoreCase)).ToList();
                // Beim Folder 'PHYSICAL' den PRESERVATION Master 
                folderNode = entryStruct.Find(modifiedMaster) ?? entryStruct.Find(preservationMaster);
            }

            return folderNode;
        }

        /// <summary>
        ///     Reads the generalFileCharacteristics (e.g. fileSizeBytes, fileMIMEType) of all files in one pass.
        ///     Key is the amdSec ID, which is referenced by the ADMID attribute of a file.
        /// </summary>
        public static IDictionary<string, IDictionary<string, string>> GetGeneralFileCharacteristics(this Mets mets)
        {
            var result = new Dictionary<string, IDictionary<string, string>>();
            foreach (var amdSec in mets.AmdSec ?? new List<AmdSecType>())
            {
                if (amdSec.ID == null || amdSec.TechMD == null || !amdSec.TechMD.Any() ||
                    !(amdSec.TechMD[0].MdWrap?.Item is MdSecTypeMdWrapXmlData wrapper) || wrapper.Any == null || !wrapper.Any.Any())
                {
                    continue;
                }

                var section = XDocument.Parse(wrapper.Any[0].OuterXml).Descendants().FirstOrDefault(n =>
                    n.Attributes().Any(a => a.Name.LocalName.Equals("id") && a.Value.Equals(Section.GeneralFileCharacteristics)));
                if (section == null)
                {
                    continue;
                }

                result[amdSec.ID] = section.Descendants()
                    .Where(n => n.Name.LocalName.Equals("key") && n.Attribute("id") != null)
                    .GroupBy(n => n.Attribute("id").Value)
                    .ToDictionary(g => g.Key, g => g.First().Value);
            }

            return result;
        }

        public static string GetImportFolderName(this Mets mets)
        {
           var structMap = GetFolderNode(mets.StructMap);
            
            var pattern = @"^[^-]+";
            
            var regex = new Regex(pattern);
            var match = regex.Match(structMap.ID);

            if (match.Success)
            {
                return match.Value;
            }

            Log.Warning("Folder name could not be extracted from METS file");
            return null;
        }
    }
}

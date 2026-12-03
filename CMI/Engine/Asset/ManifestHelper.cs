using System;
using System.IO;
using System.Threading.Tasks;
using CMI.Engine.Asset.PostProcess;
using CMI.Engine.Asset.Solr;
using Serilog;

namespace CMI.Engine.Asset
{
    public interface IManifestHelper
    {
        /// <summary>
        ///     Deletes all IIIF related files (manifests, images, content, OCR, hOcr) and Solr entries for a given manifest link
        /// </summary>
        /// <param name="manifestLink">The relative manifest link, e.g. a/b/c/manifest.json</param>
        Task DeleteIiifFiles(string manifestLink);
    }

    public class ManifestHelper : IManifestHelper
    {
        private readonly ViewerFileLocationSettings locationSettings;
        private readonly SolrConnectionInfo solrConnectionInfo;
        private readonly ISolrEngine solrEngine;

        public ManifestHelper(ViewerFileLocationSettings locationSettings, SolrConnectionInfo solrConnectionInfo, ISolrEngine solrEngine)
        {
            this.locationSettings = locationSettings;
            this.solrConnectionInfo = solrConnectionInfo;
            this.solrEngine = solrEngine;
        }

        public async Task DeleteIiifFiles(string manifestLink)
        {
            try
            {
                var separatorIndex = manifestLink.LastIndexOf('/');
                if (separatorIndex <= 0)
                {
                    Log.Warning("Cannot determine the IIIF folder of ManifestLink: {manifestLink}", manifestLink);
                    return;
                }

                var key = manifestLink.Substring(0, separatorIndex);
                var relPath = key.Replace("/", "\\");

                DeleteFolder(locationSettings.ManifestOutputSaveDirectory, relPath);
                DeleteFolder(locationSettings.OcrOutputSaveDirectory, relPath);
                DeleteFolder(locationSettings.ImageOutputSaveDirectory, relPath);
                DeleteFolder(locationSettings.ContentOutputSaveDirectory, relPath);
                DeleteFolder(solrConnectionInfo.SolrHighlightingPath, relPath);

                if (!await solrEngine.DeleteDocumentsByIdPrefix(key))
                {
                    Log.Warning("Solr delete not successful for ManifestLink: {manifestLink}", manifestLink);
                }
            }
            catch (Exception ex)
            {
                // Failing to delete old files must not break the sync
                Log.Warning(ex, "Error while deleting old IIIF files. Message is: {Message}", ex.Message);
            }
        }

        private static void DeleteFolder(string rootDirectory, string relPath)
        {
            if (string.IsNullOrWhiteSpace(rootDirectory))
            {
                return;
            }

            var folder = new DirectoryInfo(Path.Combine(rootDirectory, relPath));
            if (folder.Exists)
            {
                folder.Delete(true);
            }
        }
    }
}

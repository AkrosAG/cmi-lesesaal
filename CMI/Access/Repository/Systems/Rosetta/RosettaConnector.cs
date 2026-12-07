using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

using CMI.Access.Repository.Properties;
using Serilog;

namespace CMI.Access.Repository.Systems.Rosetta
{
    public class RosettaConnector
    {
        private readonly HttpClient httpClient;
        private readonly int maxCommandExecutionTime = Settings.Default.RepositoryTimeout;
        private readonly int maxCommandTimeout = Settings.Default.RepositoryCommandTimeout;
        private readonly string password = Settings.Default.RepositoryPassword;
        private readonly string username = Settings.Default.RepositoryUser;
        private readonly string exportIeUrl = Settings.Default.RepositoryExportIEUrl;
        private readonly string serviceUrl = Settings.Default.RepositoryServiceUrl;

        public RosettaConnector(HttpClient httpClient)
        {
            var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{username}:{password}"));
            httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            this.httpClient = httpClient;
        }
        
        public async Task<bool> StartExportAsync(string entityId)
        {
            Log.Information("Start Export entity: {entityId}", entityId);
            // e. g.: "https://app.data-archive.ethz.ch/rest/v0/ies/{0}?op=export&export_path=/transdata/eth_vls&representation_packaging=tar",
            var url = string.Format(exportIeUrl, entityId);
            var exportXml = await PostAsync(url, new StringContent(string.Empty, Encoding.UTF8, "application/xml"));
            if (string.IsNullOrEmpty(exportXml))
            {
                Log.Error($"Failed to get process URL for entity {entityId}");
                return false;
            }
            var entityExportResult = new EntityExportResult(exportXml);

            if (string.IsNullOrEmpty(entityExportResult.ProcessUrl))
            {
                Log.Error($"Failed to get process URL for entity {entityId} ErrorMessage {entityExportResult.ErrorMessage}");
                return false;
            }

            var timeoutCancellation = new CancellationTokenSource(maxCommandExecutionTime);
            try
            {
                var success =  await WaitForCompletitionAsync(entityExportResult.ProcessUrl, timeoutCancellation.Token);
                return success;
            }
            catch (OperationCanceledException)
            {
                if (timeoutCancellation.IsCancellationRequested)
                {
                    Log.Error("Export process for entity {entityId} timed out", entityId);
                }
                throw;
            }
        }

        public async Task<string> GetIntellectualEntityMetsAsync(string entityId)
        {
            var url = $"{serviceUrl}/rest/v0/ies/{entityId}/mets";
            try
            {
                var response = await httpClient.GetAsync(url);
                if (response.IsSuccessStatusCode)
                {
                    return ExtractMets(await response.Content.ReadAsStringAsync());
                }

                Log.Error("Failed to get METS for entity {entityId}: {statusCode}", entityId, response.StatusCode);
            }
            catch (HttpRequestException ex)
            {
                Log.Error(ex, "{source} - HTTP request failed: {message}", this, ex.Message);
            }
            catch (XmlException ex)
            {
                Log.Error(ex, "{source} - Invalid METS response for entity {entityId}: {message}", this, entityId, ex.Message);
            }

            return null;
        }

        // Rosetta may wrap the METS in an <ie><record> element (as CDATA or as child element)
        private static string ExtractMets(string responseXml)
        {
            var root = XDocument.Parse(responseXml).Root;
            if (root == null || root.Name.LocalName != "ie")
            {
                return responseXml;
            }

            var record = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "record");
            if (record == null)
            {
                return responseXml;
            }

            return record.HasElements ? record.Elements().First().ToString() : record.Value;
        }

        private async Task<bool> WaitForCompletitionAsync(string processUrl, CancellationToken stopToken)
        {
            processUrl = $"{Settings.Default.RepositoryServiceUrl}/{processUrl}";
            Log.Information("Getting status for export process {processUrl}", processUrl);

            while (true)
            {   
                stopToken.ThrowIfCancellationRequested();
                var response = await httpClient.GetAsync(processUrl,HttpCompletionOption.ResponseContentRead, stopToken);
                response.EnsureSuccessStatusCode();
                
                var statusXml = await response.Content.ReadAsStringAsync();
                var statusElement = XDocument.Parse(statusXml).Root.Element("status");
                
                switch (statusElement?.Value)
                {
                    case "COMPLETED_SUCCESS":
                        return true;
                    case "RUNNING":
                        Log.Debug("Process status: RUNNING");
                        break;
                    case "PENDING":
                        Log.Debug("Process status: PENDING");
                        break;
                    default:
                        Log.Error($"Failed to get status for process {processUrl}: {statusElement?.Value}");
                        return false;
                }
               
                await Task.Delay(maxCommandTimeout, stopToken);
            }
        }

        public async Task<KeyValuePair<bool, string>> PingRosetta()
        {
            var hostUrl  = $"{Settings.Default.RepositoryServiceUrl}/rest/v0/conf/general";
               
            var request = new HttpRequestMessage
            {
                RequestUri = new Uri(hostUrl),
                Method = HttpMethod.Get
            };
            var httpResult = await httpClient.SendAsync(request);
            var repositoryName = Settings.Default.RepositoryServiceUrl.Contains(".")
                ? Settings.Default.RepositoryServiceUrl.Split('.')[1]
                : Settings.Default.RepositoryServiceUrl;
            return new KeyValuePair<bool, string>(httpResult.IsSuccessStatusCode, repositoryName);
        }

        private async Task<string> PostAsync(string url, HttpContent content)
        {
            try
            {
                var response = await httpClient.PostAsync(url, content);
                if (response.IsSuccessStatusCode)
                {
                    return await response.Content.ReadAsStringAsync();
                }
            }
            catch (HttpRequestException ex)
            {
                Log.Error(ex, "{source} - HTTP request failed: {message}", this, ex.Message);
            }

            return null;
        }
    }
}

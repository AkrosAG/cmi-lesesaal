using System.Text.RegularExpressions;
using System.Threading.Tasks;
using CommonServiceLocator;
using Serilog;
using SolrNet;

namespace CMI.Engine.Asset.Solr;

public interface ISolrEngine
{
    /// <summary>
    ///     Deletes all documents whose id starts with the given path prefix
    /// </summary>
    Task<bool> DeleteDocumentsByIdPrefix(string idPrefix);
}

public class SolrEngine : ISolrEngine
{
    private readonly SolrConnectionInfo connectionInfo;

    public SolrEngine(SolrConnectionInfo connectionInfo)
    {
        this.connectionInfo = connectionInfo;
    }

    public async Task<bool> DeleteDocumentsByIdPrefix(string idPrefix)
    {
        if (connectionInfo.SolrUrl.Equals("SkipSolrForTesting"))
        {
            Log.Warning("Skip Solr for testing is enabled");
            return true;
        }

        Startup.InitContainer();
        Startup.Init<SolrRecord>(connectionInfo.SolrUrl + connectionInfo.SolrCoreName);
        var solr = ServiceLocator.Current.GetInstance<ISolrOperations<SolrRecord>>();

        var query = new SolrQuery("id:" + Regex.Replace(idPrefix + "/", @"([^\w])", @"\$1") + "*");
        var result = await solr.DeleteAsync(query);
        if (result.Status != 0)
        {
            return false;
        }

        var commitResult = await solr.CommitAsync();
        return commitResult.Status == 0;
    }
}

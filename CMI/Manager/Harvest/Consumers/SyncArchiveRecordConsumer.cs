using System;
using System.Linq;
using System.Threading.Tasks;
using CMI.Contract.Common;
using CMI.Contract.Harvest;
using CMI.Contract.Messaging;
using CMI.Manager.Harvest.Infrastructure;
using MassTransit;
using Serilog;
using Serilog.Context;

namespace CMI.Manager.Harvest.Consumers
{
    /// <summary>
    ///     Fetches ISyncArchiveRecord commands from the bus
    /// </summary>
    /// <seealso cref="ISyncArchiveRecord" />
    public class SyncArchiveRecordConsumer : IConsumer<ISyncArchiveRecord>
    {
        private readonly ICachedHarvesterSetting cachedSettings;
        private readonly IRequestClient<FindArchiveRecordRequest> findArchiveRecordClient;
        private readonly IRequestClient<ConvertArchiveRecordRequest> convertArchiveRecordClient;
        private readonly IHarvestManager harvestManager;


        /// <summary>
        ///     Initializes a new instance of the <see cref="SyncArchiveRecordConsumer" /> class.
        /// </summary>
        /// <param name="harvestManager">The harvest manager responsible for sync management.</param>
        public SyncArchiveRecordConsumer(IHarvestManager harvestManager, IRequestClient<FindArchiveRecordRequest> findArchiveRecordClient,
            IRequestClient<ConvertArchiveRecordRequest> convertArchiveRecordClient, ICachedHarvesterSetting cachedSettings)
        {
            this.harvestManager = harvestManager;
            this.findArchiveRecordClient = findArchiveRecordClient;
            this.cachedSettings = cachedSettings;
            this.convertArchiveRecordClient = convertArchiveRecordClient;
        }

        /// <summary>
        ///     Consumes the specified message from the bus.
        /// </summary>
        /// <param name="context">The context from the bus.</param>
        /// <returns>Task.</returns>
        /// <exception cref="System.NotSupportedException"></exception>
        public async Task Consume(ConsumeContext<ISyncArchiveRecord> context)
        {
            using (LogContext.PushProperty(nameof(context.ConversationId), context.ConversationId))
            {
                Log.Information("Received {CommandName} command with conversationId {ConversationId} from the bus", nameof(ISyncArchiveRecord),
                    context.ConversationId);

                var message = context.Message;
                switch (message.Action.ToLowerInvariant())
                {
                    case "update":
                        var archiveRecord = await harvestManager.BuildArchiveRecord(message.ArchiveRecordId);

                        // If no records was found it could be, that the records was deleted or put into 
                        // status "in Bearbeitung" after it was put on the queue. In this case we end
                        // sync process
                        if (archiveRecord == null)
                        {
                            await harvestManager.UpdateMutationStatus(new MutationStatusInfo
                            {
                                MutationId = context.Message.MutationId,
                                NewStatus = ActionStatus.SyncAborted,
                                ChangeFromStatus = ActionStatus.SyncInProgress,
                                ErrorMessage = "Record was not found in the database anymore. Might have been deleted in the meantime."
                            });
                            await DeleteElasticRecord(context, message);
                            return;
                        }

                        // If there was an error in building the record, the error message is returned in the error property.
                        // In that case, we will fail the error which will result in an additional try later, up to the 
                        // configured value. 
                        // This error can be raised commonly if the archive tectonic cannot be built.
                        if (archiveRecord.HasArchiveRecordBuildError)
                        {
                            await harvestManager.UpdateMutationStatus(new MutationStatusInfo
                            {
                                MutationId = context.Message.MutationId,
                                NewStatus = ActionStatus.SyncFailed,
                                ChangeFromStatus = ActionStatus.SyncInProgress,
                                ErrorMessage = archiveRecord.ArchiveRecordBuildErrorMessage
                            });
                            return;
                        }

                        // Security Check
                        // If no Metadata Access Token is present, then we end the sync process here,
                        // as this record MUST not be synced to Lesesaal
                        if (!archiveRecord.Security.MetadataAccessToken.Any())
                        {
                            await harvestManager.UpdateMutationStatus(new MutationStatusInfo
                            {
                                MutationId = context.Message.MutationId,
                                NewStatus = ActionStatus.SyncAborted,
                                ChangeFromStatus = ActionStatus.SyncInProgress,
                                ErrorMessage =
                                    "Record can not be synced to Lesesaal due to it's security level. Record should not have entered the sync queue in the first place."
                            });
                            await DeleteElasticRecord(context, message);
                            return;
                        }

                        var elasticRecord = await GetElasticArchiveRecord(archiveRecord.ArchiveRecordId);

                        // If the primary data is no longer public, the already processed primary data must be removed
                        if (elasticRecord != null && !(archiveRecord.Security.PrimaryDataDownloadAccessToken?.Contains(AccessRoles.RoleOe2) == true &&
                                                       archiveRecord.Security.PrimaryDataFulltextAccessToken?.Contains(AccessRoles.RoleOe2) == true))
                        {
                            await DeleteProcessedPrimarydata(context, elasticRecord);
                            // The manifest link is obsolete, as the primary data has been deleted
                            elasticRecord.ManifestLink = null;
                        }

                        // Does the AIS data provide a primary data link?
                        if (string.IsNullOrEmpty(archiveRecord.Metadata.PrimaryDataLink))
                        {
                            // Did the old record have a primary data link?
                            if (elasticRecord != null && !string.IsNullOrEmpty(elasticRecord.PrimaryDataLink))
                            {
                                await DeleteProcessedPrimarydata(context, elasticRecord);
                            }

                            await UpdateArchiveRecord(context, message, archiveRecord, false);
                        }
                        else
                        {
                            // Is the primary data of the existing elastic record and the ais record the same?
                            // And is the full resync option NOT set
                            if (elasticRecord != null && elasticRecord.PrimaryDataLink == archiveRecord.Metadata.PrimaryDataLink &&
                                !cachedSettings.EnableFullResync())
                            {
                                // Add the primary data from the existing record to the new ais data
                                archiveRecord.ElasticPrimaryData = elasticRecord.PrimaryData;
                                // Also add the manifest link, or we loose it
                                archiveRecord.Metadata.ManifestLink = elasticRecord.ManifestLink;
                                await UpdateArchiveRecord(context, message, archiveRecord, false);
                            }
                            else
                            {
                                // So we have to do a sync with primary data
                                // As the export of the DIR does rely on metadata that is fetched from elastic,
                                // we are going to update/insert the archive record in Elastic (but without the extracted OCR first)
                                // The update in the index should be done quickly, so when the data is needed from the DIR it will be available
                                // First also copy an eventually existing manifest link, so the current data is still available to the user
                                archiveRecord.Metadata.ManifestLink = elasticRecord?.ManifestLink;
                                await UpdateArchiveRecord(context, message, archiveRecord, true);

                                // Now start getting the metadata info of the DIR package
                                var ep = await context.GetSendEndpoint(new Uri(context.SourceAddress,
                                    BusConstants.RepositoryManagerReadPackageMetadataMessageQueue));
                                await ep.Send<IArchiveRecordAppendPackageMetadata>(new
                                {
                                    message.MutationId,
                                    ArchiveRecord = archiveRecord,
                                    ElasticRecord = await ConvertArchiveRecord(archiveRecord)
                                });
                                Log.Information("Put {CommandName} message on repository queue queue with mutation ID: {MutationId}",
                                    nameof(IScheduleForPackageSync), context.Message.MutationId);
                            }
                        }

                        break;
                    case "delete":
                        elasticRecord = await GetElasticArchiveRecord(message.ArchiveRecordId);
                        if (elasticRecord != null)
                        {
                            await DeleteProcessedPrimarydata(context, elasticRecord);
                            await DeleteElasticRecord(context, message);
                        }
                        else
                        {
                            await harvestManager.UpdateMutationStatus(new MutationStatusInfo
                            {
                                MutationId = context.Message.MutationId,
                                NewStatus = ActionStatus.SyncAborted,
                                ArchiveRecordId = message.ArchiveRecordId,
                                ChangeFromStatus = ActionStatus.SyncInProgress,
                                ErrorMessage = "Record could not be deleted because the archive record was not found in Elastic."
                            });
                        }
                        break;
                    default:
                        throw new NotSupportedException($"The action: {message.Action} is not a supported action name!");
                }
            }
        }

        private static async Task DeleteProcessedPrimarydata(ConsumeContext<ISyncArchiveRecord> context, ElasticArchiveRecord elasticRecord)
        {
            var epDelCache = await context.GetSendEndpoint(new Uri(context.SourceAddress, BusConstants.CacheDeleteFile));
            await epDelCache.Send<IDeleteFileFromCache>(new
            {
                elasticRecord.ArchiveRecordId
            });
            Log.Information("Put {CommandName} message on cache queue with mutation ID: {MutationId}",
                nameof(IDeleteFileFromCache), context.Message.MutationId);

            if (!string.IsNullOrWhiteSpace(elasticRecord.ManifestLink))
            {
                var epDelIiif = await context.GetSendEndpoint(new Uri(context.SourceAddress, BusConstants.AssetManagerDeleteViewerFiles));
                await epDelIiif.Send<IDeleteViewerFiles>(new
                {
                    elasticRecord.ManifestLink
                });
                Log.Information("Put {CommandName} message on asset queue with mutation ID: {MutationId}",
                    nameof(IDeleteViewerFiles), context.Message.MutationId);
            }
        }

        private static async Task DeleteElasticRecord(ConsumeContext<ISyncArchiveRecord> context, ISyncArchiveRecord message)
        {
            var epDelete = await context.GetSendEndpoint(new Uri(context.SourceAddress,
                BusConstants.IndexManagerRemoveArchiveRecordMessageQueue));
            await epDelete.Send<IRemoveArchiveRecord>(new
            {
                message.MutationId,
                message.ArchiveRecordId
            });
            Log.Information("Put {CommandName} message on index queue with mutation ID: {MutationId}", nameof(IRemoveArchiveRecord),
                context.Message.MutationId);
        }

        private static async Task UpdateArchiveRecord(ConsumeContext<ISyncArchiveRecord> context, ISyncArchiveRecord message,
            ArchiveRecord archiveRecord, bool doNotReportCompletion)
        {
            var ep = await context.GetSendEndpoint(new Uri(context.SourceAddress, BusConstants.IndexManagerUpdateArchiveRecordMessageQueue));
            await ep.Send<IUpdateArchiveRecord>(new
            {
                message.MutationId,
                ArchiveRecord = archiveRecord,
                doNotReportCompletion
            });
            Log.Information("Put {CommandName} message on index queue with mutation ID: {MutationId}", nameof(IUpdateArchiveRecord),
                context.Message.MutationId);
        }


        private async Task<ElasticArchiveRecord> ConvertArchiveRecord(ArchiveRecord archiveRecord)
        {
            var result = await convertArchiveRecordClient.GetResponse<ConvertArchiveRecordResponse>(new ConvertArchiveRecordRequest
                { ArchiveRecord = archiveRecord  });
            return result.Message.ElasticArchiveRecord;
        }

        private async Task<ElasticArchiveRecord> GetElasticArchiveRecord(string archiveRecordId)
        {
            try
            {
                var result = await findArchiveRecordClient.GetResponse<FindArchiveRecordResponse>(new FindArchiveRecordRequest
                    {ArchiveRecordId = archiveRecordId, IncludeFulltextContent = true});
                return result.Message.ElasticArchiveRecord;
            }
            catch (Exception)
            {
                Log.Information( $"ArchiveRecord {archiveRecordId} is not yet stored in Elastic.");
                return null;
            }
        }
    }
}
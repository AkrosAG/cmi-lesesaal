using System.Threading.Tasks;
using CMI.Contract.Messaging;
using CMI.Engine.Asset;
using MassTransit;
using Serilog;

namespace CMI.Manager.Asset.Consumers
{
    public class DeleteViewerFilesConsumer : IConsumer<IDeleteViewerFiles>
    {
        private readonly IManifestHelper manifestHelper;

        public DeleteViewerFilesConsumer(IManifestHelper manifestHelper)
        {
            this.manifestHelper = manifestHelper;
        }

        public async Task Consume(ConsumeContext<IDeleteViewerFiles> context)
        {
            Log.Information("Received {CommandName} command with conversationId {ConversationId} from the bus",
                nameof(IDeleteViewerFiles), context.ConversationId);

            await manifestHelper.DeleteIiifFiles(context.Message.ManifestLink);
        }
    }
}

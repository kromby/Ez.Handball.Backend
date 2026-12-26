using Microsoft.Azure.Functions.Worker;

namespace Ez.Handball.Ingestion.Functions;

internal static class PipelineBlobTrigger
{
    // Production runs on Flex Consumption, which only supports Event Grid as a blob trigger source;
    // a polling trigger deploys but never runs. Azurite can't emit Event Grid events, so Debug
    // builds (`func start`) poll the container instead. See "Event Grid blob triggers" in the runbook.
#if DEBUG
    internal const BlobTriggerSource Source = BlobTriggerSource.LogsAndContainerScan;
#else
    internal const BlobTriggerSource Source = BlobTriggerSource.EventGrid;
#endif
}

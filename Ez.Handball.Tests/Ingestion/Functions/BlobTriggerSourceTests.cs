using System.Reflection;
using Ez.Handball.Ingestion.Functions;
using Microsoft.Azure.Functions.Worker;

namespace Ez.Handball.Tests.Ingestion.Functions;

public class BlobTriggerSourceTests
{
    // Flex Consumption refuses to index a polling blob trigger: the function shows as deployed but
    // never runs. Every blob trigger, including future ones, must be Event Grid-based in Release.
    [Fact]
    public void EveryBlobTrigger_UsesTheSourceItsHostSupports()
    {
#if DEBUG
        const BlobTriggerSource expected = BlobTriggerSource.LogsAndContainerScan;
#else
        const BlobTriggerSource expected = BlobTriggerSource.EventGrid;
#endif

        var triggers = typeof(ParseMatchFunction).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods())
            .Where(method => method.GetCustomAttribute<FunctionAttribute>() is not null)
            .SelectMany(method => method.GetParameters(), (method, parameter) => new
            {
                Function = method.GetCustomAttribute<FunctionAttribute>()!.Name,
                Trigger = parameter.GetCustomAttribute<BlobTriggerAttribute>()
            })
            .Where(x => x.Trigger is not null)
            .ToDictionary(x => x.Function, x => x.Trigger!.Source);

        Assert.Equal(
            new[] { "FetchMatchDetails", "ParseMatch", "ParsePlayers" },
            triggers.Keys.Order(StringComparer.Ordinal));
        Assert.All(triggers.Values, source => Assert.Equal(expected, source));
    }
}

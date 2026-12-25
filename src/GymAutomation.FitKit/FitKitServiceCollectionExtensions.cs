using GymAutomation.FitKit;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the FitKit provider.</summary>
public static class FitKitServiceCollectionExtensions
{
    /// <summary>Adds <see cref="FitKitConnector"/> under the partner name <c>fitkit</c>.</summary>
    public static GymAutomationBuilder AddFitKit(this GymAutomationBuilder builder, Action<FitKitOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = new FitKitOptions();
        configure?.Invoke(options);
        return builder.AddConnector(FitKitConnector.PartnerName, (_, http) => new FitKitConnector(http, options));
    }
}

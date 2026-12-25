using GymAutomation.Sportmaster;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the Sportmaster provider.</summary>
public static class SportmasterServiceCollectionExtensions
{
    /// <summary>Adds <see cref="SportmasterConnector"/> under the partner name <c>sportmaster</c>.</summary>
    public static GymAutomationBuilder AddSportmaster(this GymAutomationBuilder builder, Action<SportmasterOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = new SportmasterOptions();
        configure?.Invoke(options);
        return builder.AddConnector(SportmasterConnector.PartnerName, (_, http) => new SportmasterConnector(http, options));
    }
}

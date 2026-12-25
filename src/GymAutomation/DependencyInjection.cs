using System.Text.RegularExpressions;
using GymAutomation;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers GymAutomation with dependency injection.</summary>
public static class GymAutomationServiceCollectionExtensions
{
    /// <summary>
    /// Starts GymAutomation registration. Add providers on the returned builder, for example
    /// <c>services.AddGymAutomation().AddSportmaster().AddFitKit()</c>.
    /// </summary>
    public static GymAutomationBuilder AddGymAutomation(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHttpClient();
        return new GymAutomationBuilder(services);
    }
}

/// <summary>
/// Adds partner connectors. Each connector is registered as a singleton three ways: as its own type, as
/// <c>IEnumerable&lt;IPartnerConnector&gt;</c>, and as a keyed <see cref="IPartnerConnector"/> under its partner name
/// (<c>[FromKeyedServices("fitkit")] IPartnerConnector</c>). Each gets a named <see cref="HttpClient"/>
/// (<see cref="HttpClientName"/>) that keeps no cookies and follows no redirects.
/// </summary>
public sealed partial class GymAutomationBuilder
{
    internal GymAutomationBuilder(IServiceCollection services) => Services = services;

    /// <summary>The service collection being configured.</summary>
    public IServiceCollection Services { get; }

    /// <summary>
    /// Name of the <see cref="HttpClient"/> a partner's connector uses, for further configuration with
    /// <c>services.AddHttpClient(GymAutomationBuilder.HttpClientName("fitkit"))</c>. Avoid retry handlers that
    /// repeat POST requests: a retried login counts as another login attempt.
    /// </summary>
    public static string HttpClientName(string partner) => $"GymAutomation.{partner}";

    /// <summary>
    /// Registers a connector built by <paramref name="factory"/>. The factory receives the service provider and a
    /// function returning the partner's named <see cref="HttpClient"/>; pass that function to the
    /// <see cref="PartnerConnector(Func{HttpClient})"/> constructor.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="partner"/> is not a lower-case name of letters, digits and dashes.</exception>
    /// <exception cref="InvalidOperationException">A connector for <paramref name="partner"/> is already registered.</exception>
    public GymAutomationBuilder AddConnector<TConnector>(string partner, Func<IServiceProvider, Func<HttpClient>, TConnector> factory)
        where TConnector : class, IPartnerConnector
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (partner is null || !PartnerNamePattern().IsMatch(partner))
            throw new ArgumentException($"Partner name '{partner}' must be lower-case letters, digits and dashes, starting with a letter.", nameof(partner));
        if (Services.Any(d => d.ServiceType == typeof(IPartnerConnector) && d.IsKeyedService && Equals(d.ServiceKey, partner)))
            throw new InvalidOperationException($"A connector for '{partner}' is already registered.");

        var clientName = HttpClientName(partner);
        Services.AddHttpClient(clientName).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            UseCookies = false,        // one account's cookies must never reach another account's request
            AllowAutoRedirect = false, // a redirect would drop the Authorization header
        });

        Services.AddKeyedSingleton<IPartnerConnector>(partner, (sp, _) =>
        {
            var httpFactory = sp.GetRequiredService<IHttpClientFactory>();
            var connector = factory(sp, () => httpFactory.CreateClient(clientName));
            if (connector.Partner != partner)
                throw new InvalidOperationException($"{typeof(TConnector).Name} reports partner '{connector.Partner}' but was registered as '{partner}'.");
            return connector;
        });
        Services.AddSingleton(sp => sp.GetRequiredKeyedService<IPartnerConnector>(partner));
        Services.TryAddSingleton(sp => (TConnector)sp.GetRequiredKeyedService<IPartnerConnector>(partner));
        return this;
    }

    /// <summary>
    /// Registers a connector created with <see cref="ActivatorUtilities"/>: its constructor takes a
    /// <c>Func&lt;HttpClient&gt;</c> plus any services from the container.
    /// </summary>
    public GymAutomationBuilder AddConnector<TConnector>(string partner) where TConnector : class, IPartnerConnector =>
        AddConnector(partner, (sp, http) => ActivatorUtilities.CreateInstance<TConnector>(sp, http));

    [GeneratedRegex("^[a-z][a-z0-9-]*$")]
    private static partial Regex PartnerNamePattern();
}

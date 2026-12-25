using GymAutomation.FitKit;
using GymAutomation.Sportmaster;
using Microsoft.Extensions.DependencyInjection;

namespace GymAutomation.Tests;

public class DependencyInjectionTests
{
    private static ServiceProvider Build(Action<GymAutomationBuilder> configure)
    {
        var services = new ServiceCollection();
        configure(services.AddGymAutomation());
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    [Fact]
    public void Connectors_resolve_by_enumeration_by_key_and_by_type_as_one_singleton()
    {
        using var sp = Build(b => b.AddSportmaster().AddFitKit(o => o.Language = "mk").AddConnector<FakeConnector>("fake"));

        var all = sp.GetServices<IPartnerConnector>().ToList();
        Assert.Equal(["sportmaster", "fitkit", "fake"], all.Select(c => c.Partner));

        var fitkit = sp.GetRequiredKeyedService<IPartnerConnector>(FitKitConnector.PartnerName);
        Assert.Same(fitkit, sp.GetRequiredService<FitKitConnector>());
        Assert.Same(fitkit, all[1]);
        Assert.Same(sp.GetRequiredService<SportmasterConnector>(), sp.GetRequiredKeyedService<IPartnerConnector>("sportmaster"));
    }

    [Fact]
    public void One_provider_alone_registers_only_itself()
    {
        using var sp = Build(b => b.AddFitKit());
        Assert.Equal(["fitkit"], sp.GetServices<IPartnerConnector>().Select(c => c.Partner));
        Assert.Null(sp.GetKeyedService<IPartnerConnector>("sportmaster"));
    }

    [Fact]
    public void Each_partner_http_client_keeps_no_cookies_and_follows_no_redirects()
    {
        using var sp = Build(b => b.AddSportmaster());
        var handler = sp.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(GymAutomationBuilder.HttpClientName("sportmaster"));
        while (handler is DelegatingHandler d) handler = d.InnerHandler!;

        var primary = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.False(primary.UseCookies);
        Assert.False(primary.AllowAutoRedirect);
    }

    [Fact]
    public void Registering_a_partner_twice_is_refused()
    {
        var builder = new ServiceCollection().AddGymAutomation().AddFitKit();
        Assert.Throws<InvalidOperationException>(() => builder.AddFitKit());
    }

    [Theory]
    [InlineData("FitKit")]
    [InlineData("")]
    [InlineData("1fit")]
    [InlineData("fit kit")]
    public void Partner_names_must_be_lower_case_identifiers(string name) =>
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddGymAutomation().AddConnector<FakeConnector>(name));

    [Fact]
    public void A_connector_whose_name_differs_from_its_registration_fails_on_resolve()
    {
        using var sp = Build(b => b.AddConnector("other", (_, http) => new FakeConnector(http)));
        var ex = Assert.Throws<InvalidOperationException>(() => sp.GetRequiredKeyedService<IPartnerConnector>("other"));
        Assert.Contains("'fake'", ex.Message);
    }
}

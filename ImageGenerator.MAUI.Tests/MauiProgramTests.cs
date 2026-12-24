using FluentAssertions;
using ImageGenerator.MAUI.Core.Domain.Descriptors;
using ImageGenerator.MAUI.Infrastructure.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace ImageGenerator.MAUI.Tests;

/// <summary>
/// The app's registrations, validated without the MAUI host: that one needs a WinUI thread. Validation
/// only looks constructor parameters up, so no page or view model is created.
/// </summary>
public sealed class MauiProgramTests
{
    private static ServiceCollection AppServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<App>(); // UseMauiApp registers it in the app
        MauiProgram.RegisterServices(services);
        return services;
    }

    private static ServiceProvider Build(IServiceCollection services) => services.BuildServiceProvider(
        new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

    [Fact]
    public void EveryRequiredService_IsRegistered()
    {
        var act = () => Build(AppServices()).Dispose();

        act.Should().NotThrow();
    }

    /// <summary>
    /// ValidateOnBuild accepts a missing optional parameter: the app starts with null there, and the
    /// feature behind it is silently off.
    /// </summary>
    [Fact]
    public void EveryOptionalAppService_IsRegisteredToo() => MissingOptionalServices(AppServices()).Should().BeEmpty();

    [Fact]
    public void ModelRegistry_ResolvesWithEveryProductionDescriptor()
    {
        // The descriptors are registered through factories, which validation does not look into.
        using var provider = Build(AppServices());

        provider.GetRequiredService<IModelDescriptorRegistry>().Seeds.Select(s => s.Value)
            .Should().BeEquivalentTo(ModelDescriptorRegistry.Default().Seeds.Select(s => s.Value));
    }

    private static IEnumerable<string> MissingOptionalServices(IServiceCollection services)
    {
        var app = typeof(MauiProgram).Assembly;
        var registered = services.Select(d => d.ServiceType).ToHashSet();
        return
            from descriptor in services
            where !descriptor.IsKeyedService && descriptor.ImplementationType?.Assembly == app
            from constructor in descriptor.ImplementationType!.GetConstructors()
            from parameter in constructor.GetParameters()
            where parameter.HasDefaultValue && parameter.ParameterType.Assembly == app
            where !registered.Contains(parameter.ParameterType)
            select $"{descriptor.ImplementationType.Name} gets null for {parameter.ParameterType.Name} {parameter.Name}";
    }
}

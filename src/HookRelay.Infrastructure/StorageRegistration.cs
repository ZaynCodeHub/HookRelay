using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HookRelay.Infrastructure;

public static class StorageRegistration
{
    public static IServiceCollection AddHookRelayStorage(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(configuration);
        services.AddDbContextPool<RelayDbContext>((provider, options) =>
        {
            var connectionString = provider.GetRequiredService<IConfiguration>().GetConnectionString("HookRelay")
                ?? throw new InvalidOperationException("Set ConnectionStrings__HookRelay to the PostgreSQL connection string.");
            options.UseNpgsql(connectionString);
        });
        services.AddScoped<EventIngestion>();
        services.AddScoped<DeliveryQueue>();
        services.AddScoped<RelayAnalytics>();
        return services;
    }
}

public sealed class RelayDbDesignFactory : IDesignTimeDbContextFactory<RelayDbContext>
{
    public RelayDbContext CreateDbContext(string[] args)
    {
        var configurationValue = Environment.GetEnvironmentVariable("ConnectionStrings__HookRelay");
        var connectionString = configurationValue ?? "Host=localhost;Database=hookrelay;Username=hookrelay";
        return new RelayDbContext(new DbContextOptionsBuilder<RelayDbContext>().UseNpgsql(connectionString).Options);
    }
}

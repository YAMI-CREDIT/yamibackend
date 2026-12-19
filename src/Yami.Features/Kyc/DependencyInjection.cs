using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Amazon;
using Amazon.Rekognition;
using StackExchange.Redis;

public static class KycModule
{
    public static IServiceCollection AddKyc(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var connectionString =
            configuration.GetConnectionString("DefaultConnection")
            ?? Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection");

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "Database connection string is missing.");
        }

        services.AddDbContext<KycDbContext>(options =>
            options.UseNpgsql(connectionString));

        var redisConnectionString = configuration["REDIS_CONNECTION_STRING"]
            ?? Environment.GetEnvironmentVariable("REDIS_CONNECTION_STRING");
        if (string.IsNullOrWhiteSpace(redisConnectionString))
        {
            throw new InvalidOperationException("REDIS_CONNECTION_STRING is not configured.");
        }

        services.AddSingleton<IConnectionMultiplexer>(
            _ => ConnectionMultiplexer.Connect(redisConnectionString));
        services.Configure<KycOptions>(configuration.GetSection("Kyc"));
        services.Configure<RekognitionOptions>(configuration.GetSection("Kyc"));
        services.AddHttpClient<IUserVerificationProvider, VeripineUserVerificationProvider>();
        services.AddScoped<IRekognitionProvider, RekognitionProvider>();
        services.AddScoped<IBusinessVerificationProvider, BusinessVerificationProvider>();
        services.AddSingleton<IAmazonRekognition>(_ =>
        {
            var region = configuration["Kyc:AwsRegion"] ?? "eu-west-2";
            return new AmazonRekognitionClient(RegionEndpoint.GetBySystemName(region));
        });

        services.AddScoped<IKycService, KycService>();

        return services;
    }
}

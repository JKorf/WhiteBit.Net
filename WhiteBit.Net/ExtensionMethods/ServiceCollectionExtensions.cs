using CryptoExchange.Net;
using CryptoExchange.Net.Clients;
using CryptoExchange.Net.Interfaces;
using CryptoExchange.Net.Interfaces.Clients;
using CryptoExchange.Net.OrderBook.V2.Interfaces;
using CryptoExchange.Net.SharedApis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Net.Http;
using System.Threading;
using WhiteBit.Net;
using WhiteBit.Net.Clients;
using WhiteBit.Net.Interfaces;
using WhiteBit.Net.Interfaces.Clients;
using WhiteBit.Net.Objects.Options;
using WhiteBit.Net.SymbolOrderBooks;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>
    /// Extensions for DI
    /// </summary>
    public static class ServiceCollectionExtensions
    {

        /// <summary>
        /// Add services such as the IWhiteBitRestClient and IWhiteBitSocketClient. Configures the services based on the provided configuration.<br />
        /// See <see href="https://github.com/JKorf/WhiteBit.Net/blob/main/Examples/example-config.json" /> for an example of how to set up the configuration.
        /// </summary>
        /// <param name="services">The service collection</param>
        /// <param name="configuration">The configuration(section) containing the options</param>
        /// <returns></returns>
        public static IServiceCollection AddWhiteBit(
            this IServiceCollection services,
            IConfiguration configuration)
        {
            var options = WhiteBitOptions.CreateFromConfiguration(configuration);

            services.AddSingleton(Options.Options.Create(options.Rest));
            services.AddSingleton(Options.Options.Create(options.Socket));
            services.AddSingleton(Options.Options.Create(options));

            return AddWhiteBitCore(services, options.SocketClientLifeTime);
        }

        /// <summary>
        /// Add services such as the IWhiteBitRestClient and IWhiteBitSocketClient. Services will be configured based on the provided options.
        /// </summary>
        /// <param name="services">The service collection</param>
        /// <param name="optionsDelegate">Set options for the WhiteBit services</param>
        /// <returns></returns>
        public static IServiceCollection AddWhiteBit(
            this IServiceCollection services,
            Action<WhiteBitOptions>? optionsDelegate = null)
        {
            var options = WhiteBitOptions.Create(optionsDelegate);

            services.AddSingleton(Options.Options.Create(options.Rest));
            services.AddSingleton(Options.Options.Create(options.Socket));
            services.AddSingleton(Options.Options.Create(options));

            return AddWhiteBitCore(services, options.SocketClientLifeTime);
        }

        private static IServiceCollection AddWhiteBitCore(
            this IServiceCollection services,
            ServiceLifetime? socketClientLifeTime = null)
        {

            services.AddHttpClient<IWhiteBitRestClient, WhiteBitRestClient>((client, serviceProvider) =>
            {
                var options = serviceProvider.GetRequiredService<IOptions<WhiteBitRestOptions>>().Value;
                client.Timeout = options.RequestTimeout;
                return new WhiteBitRestClient(client, serviceProvider.GetRequiredService<ILoggerFactory>(), serviceProvider.GetRequiredService<IOptions<WhiteBitRestOptions>>());
            }).ConfigurePrimaryHttpMessageHandler((serviceProvider) => {
                var options = serviceProvider.GetRequiredService<IOptions<WhiteBitRestOptions>>().Value;
                return LibraryHelpers.CreateHttpClientMessageHandler(options);
            }).SetHandlerLifetime(Timeout.InfiniteTimeSpan);
            services.Add(new ServiceDescriptor(typeof(IWhiteBitSocketClient), x => { return new WhiteBitSocketClient(x.GetRequiredService<IOptions<WhiteBitSocketOptions>>(), x.GetRequiredService<ILoggerFactory>()); }, socketClientLifeTime ?? ServiceLifetime.Singleton));

            services.AddTransient<IClientOrderBookFactory, WhiteBitClientOrderBookFactory>();
            services.AddTransient<IWhiteBitOrderBookFactory, WhiteBitOrderBookFactory>();
            services.AddTransient<IWhiteBitTrackerFactory, WhiteBitTrackerFactory>();
            services.AddTransient<ITrackerFactory, WhiteBitTrackerFactory>();
            services.AddSingleton<IWhiteBitUserClientProvider, WhiteBitUserClientProvider>(x =>
            new WhiteBitUserClientProvider(
                x.GetRequiredService<IHttpClientFactory>().CreateClient(typeof(IWhiteBitRestClient).Name),
                x.GetRequiredService<ILoggerFactory>(),
                x.GetRequiredService<IOptions<WhiteBitRestOptions>>(),
                x.GetRequiredService<IOptions<WhiteBitSocketOptions>>()));

            services.RegisterSharedRestInterfaces(x => x.GetRequiredService<IWhiteBitRestClient>().V4Api.SharedClient);
            services.RegisterSharedSocketInterfaces(x => x.GetRequiredService<IWhiteBitSocketClient>().V4Api.SharedClient);

            services.RegisterSharedApiClient<
                IWhiteBitSharedApiClient,
                WhiteBitSharedApiClient>(sharedApis => sharedApis
                    .Add(client => client.V4Rest)
                    .Add(client => client.V4Socket)
                    );

            return services;
        }
    }
}

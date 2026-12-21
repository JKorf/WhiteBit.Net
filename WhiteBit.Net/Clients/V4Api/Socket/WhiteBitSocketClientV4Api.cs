using CryptoExchange.Net;
using CryptoExchange.Net.Authentication;
using CryptoExchange.Net.Clients;
using CryptoExchange.Net.Converters.MessageParsing;
using CryptoExchange.Net.Converters.MessageParsing.DynamicConverters;
using CryptoExchange.Net.Converters.SystemTextJson;
using CryptoExchange.Net.Interfaces;
using CryptoExchange.Net.Objects;
using CryptoExchange.Net.Objects.Errors;
using CryptoExchange.Net.Objects.Sockets;
using CryptoExchange.Net.RateLimiting.Guards;
using CryptoExchange.Net.SharedApis;
using CryptoExchange.Net.Sockets;
using CryptoExchange.Net.Sockets.Default;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using WhiteBit.Net.Clients.MessageHandlers;
using WhiteBit.Net.Enums;
using WhiteBit.Net.Interfaces.Clients.V4Api;
using WhiteBit.Net.Objects.Internal;
using WhiteBit.Net.Objects.Models;
using WhiteBit.Net.Objects.Options;
using WhiteBit.Net.Objects.Sockets;
using WhiteBit.Net.Objects.Sockets.Subscriptions;

namespace WhiteBit.Net.Clients.V4Api
{
    /// <summary>
    /// Client providing access to the WhiteBit V4 websocket Api
    /// </summary>
    internal partial class WhiteBitSocketClientV4Api : SocketApiClient<WhiteBitEnvironment, WhiteBitAuthenticationProvider, WhiteBitCredentials>, IWhiteBitSocketClientV4Api
    {
        #region fields

        private readonly Lazy<WhiteBitSocketClientV4SharedApi> _sharedApi;

        /// <inheritdoc />
        public new WhiteBitSocketOptions ClientOptions => (WhiteBitSocketOptions)base.ClientOptions;

        private static readonly ConcurrentDictionary<string, CachedToken> _tokenCache = new();

        protected override ErrorMapping ErrorMapping => WhiteBitErrors.SocketErrors;
        #endregion

        #region constructor/destructor

        /// <summary>
        /// ctor
        /// </summary>
        internal WhiteBitSocketClientV4Api(ILoggerFactory? loggerFactory, WhiteBitSocketOptions options) :
            base(loggerFactory, WhiteBitExchange.ExchangeName, options.Environment.SocketClientAddress!, options, options.V4Options)
        {
            RateLimiter = WhiteBitExchange.RateLimiter.WhiteBitSocket;

            KeepAliveInterval = TimeSpan.Zero; // Server doesn't correctly respond to ping frames

            _sharedApi = new(() => new WhiteBitSocketClientV4SharedApi(this));

            RegisterPeriodicQuery(
                "Ping",
                TimeSpan.FromSeconds(30),
                x => new WhiteBitQuery<object>(this, new WhiteBitSocketRequest() { Id = ExchangeHelpers.NextId(), Method = "ping", Request = [] }, false) { RequestTimeout = TimeSpan.FromSeconds(5) },
                (connection, result) =>
                {
                    if (result.Error?.ErrorType == ErrorType.Timeout)
                    {
                        // Ping timeout, reconnect
                        _logger.LogWarning("[Sckt {SocketId}] Ping response timeout, reconnecting", connection.SocketId);
                        _ = connection.TriggerReconnectAsync();
                    }
                });
        }
        #endregion

        private readonly HashSet<string> _preventMultipleSubscriptions = [
            "trades", "lastprice", "market", "bookTicker", "candles_update", "premiumIndex",
            "ordersPending", "otoOrdersPending", "ordersExecuted", "deals", "balanceSpot", "balanceMargin",
            "positionsMargin", "borrowsMargin", "positionsAccountMargin", "borrowsAccountMargin", "ADLQuantile"];
        protected override bool RouteIsCompatible(string route1, string route2)
        {
            // Prevent multiple trade, ticker, order, balance etc subscriptions on the same connection, the server keeps one
            // subscription per channel on a connection and a new subscribe replaces the symbol list of the previous one.
            // Only the depth channel can add symbols to an existing subscription.
            // Allow different subscription types
            foreach(var item in _preventMultipleSubscriptions)
            {
                if (route1.StartsWith(item) && route2.StartsWith(item))
                    return false;
            }

            return true;
        }

        /// <inheritdoc />
        protected override IMessageSerializer CreateSerializer() => new SystemTextJsonMessageSerializer(WhiteBitExchange._serializerContext);

        public override ISocketMessageHandler CreateMessageConverter(WebSocketMessageType messageType) => new WhiteBitSocketMessageHandler();

        /// <inheritdoc />
        protected override WhiteBitAuthenticationProvider CreateAuthenticationProvider(WhiteBitCredentials credentials)
            => new WhiteBitAuthenticationProvider(credentials, ClientOptions.NonceProvider ?? new WhiteBitNonceProvider());

        #region Trades

        /// <inheritdoc />
        public async Task<QueryResult<WhiteBitSocketTrade[]>> GetTradeHistoryAsync(string symbol, int limit, long? fromId = null, CancellationToken ct = default)
        {
            return await QueryAsync<WhiteBitSocketTrade[]>(
                "trades_request",
                false,
                ct,
                symbol,
                limit,
                fromId ?? 0).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<WebSocketResult<UpdateSubscription>> SubscribeToTradeUpdatesAsync(string symbol, Action<DataEvent<WhiteBitTradeUpdate>> onMessage, CancellationToken ct = default)
            => await SubscribeToTradeUpdatesAsync([symbol], onMessage, ct).ConfigureAwait(false);

        /// <inheritdoc />
        public async Task<WebSocketResult<UpdateSubscription>> SubscribeToTradeUpdatesAsync(IEnumerable<string> symbols, Action<DataEvent<WhiteBitTradeUpdate>> onMessage, CancellationToken ct = default)
        {
            var internalHandler = new Action<DateTime, string?, int, WhiteBitSocketUpdate<WhiteBitTradeUpdate>>((receiveTime, originalData, invocations, data) =>
            {
                DateTime? timestamp = data.Data!.Trades.Length > 0 ? data.Data.Trades.Max(x => x.Timestamp) : null;
                if (timestamp != null)
                    UpdateTimeOffset(timestamp.Value);

                onMessage(
                    new DataEvent<WhiteBitTradeUpdate>(WhiteBitExchange.ExchangeName, data.Data!, receiveTime, originalData)
                        .WithUpdateType(invocations == 1 ? SocketUpdateType.Snapshot : SocketUpdateType.Update)
                        .WithDataTimestamp(timestamp, GetTimeOffset())
                        .WithStreamId("trades")
                        .WithSymbol(data.Data.Symbol)
                    );
            });

            var subscription = new WhiteBitSubscription<WhiteBitTradeUpdate>(_logger, this, "trades", symbols.ToArray(), internalHandler, false);
            return await SubscribeAsync(BaseAddress.AppendPath("ws"), subscription, ct).ConfigureAwait(false);
        }

        #endregion

        #region Last Price

        /// <inheritdoc />
        public async Task<QueryResult<decimal>> GetLastPriceAsync(string symbol, CancellationToken ct = default)
        {
            var result = await QueryAsync<decimal?>(
                "lastprice_request",
                false,
                ct,
                symbol).ConfigureAwait(false);
            if (!result.Success)
                return QueryResult.Fail<decimal>(result);

            return QueryResult.Ok(result, result.Data ?? default);
        }

        /// <inheritdoc />
        public async Task<WebSocketResult<UpdateSubscription>> SubscribeToLastPriceUpdatesAsync(string symbol, Action<DataEvent<WhiteBitLastPriceUpdate>> onMessage, CancellationToken ct = default)
            => await SubscribeToLastPriceUpdatesAsync([symbol], onMessage, ct).ConfigureAwait(false);

        /// <inheritdoc />
        public async Task<WebSocketResult<UpdateSubscription>> SubscribeToLastPriceUpdatesAsync(IEnumerable<string> symbols, Action<DataEvent<WhiteBitLastPriceUpdate>> onMessage, CancellationToken ct = default)
        {
            var internalHandler = new Action<DateTime, string?, int, WhiteBitSocketUpdate<WhiteBitLastPriceUpdate>>((receiveTime, originalData, invocations, data) =>
            {
                onMessage(
                    new DataEvent<WhiteBitLastPriceUpdate>(WhiteBitExchange.ExchangeName, data.Data!, receiveTime, originalData)
                        .WithUpdateType(SocketUpdateType.Update)
                        .WithStreamId("lastprice")
                        .WithSymbol(data.Data!.Symbol)
                    );
            });

            var subscription = new WhiteBitSubscription<WhiteBitLastPriceUpdate>(_logger, this, "lastprice", symbols.ToArray(), internalHandler, false);
            return await SubscribeAsync(BaseAddress.AppendPath("ws"), subscription, ct).ConfigureAwait(false);
        }

        #endregion

        #region Ticker

        /// <inheritdoc />
        public async Task<QueryResult<WhiteBitSocketTicker>> GetTickerAsync(string symbol, CancellationToken ct = default)
        {
            return await QueryAsync<WhiteBitSocketTicker>(
                "market_request",
                false,
                ct,
                symbol,
                86400).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<WebSocketResult<UpdateSubscription>> SubscribeToTickerUpdatesAsync(string symbol, Action<DataEvent<WhiteBitTickerUpdate>> onMessage, CancellationToken ct = default)
            => await SubscribeToTickerUpdatesAsync([symbol], onMessage, ct).ConfigureAwait(false);

        /// <inheritdoc />
        public async Task<WebSocketResult<UpdateSubscription>> SubscribeToTickerUpdatesAsync(IEnumerable<string> symbols, Action<DataEvent<WhiteBitTickerUpdate>> onMessage, CancellationToken ct = default)
        {
            var internalHandler = new Action<DateTime, string?, int, WhiteBitSocketUpdate<WhiteBitTickerUpdate>>((receiveTime, originalData, invocations, data) =>
            {
                onMessage(
                    new DataEvent<WhiteBitTickerUpdate>(WhiteBitExchange.ExchangeName, data.Data!, receiveTime, originalData)
                        .WithUpdateType(SocketUpdateType.Update)
                        .WithStreamId("bookTicker")
                        .WithSymbol(data.Data!.Symbol)
                    );
            });

            var subscription = new WhiteBitSubscription<WhiteBitTickerUpdate>(_logger, this, "market", symbols.ToArray(), internalHandler, false);
            return await SubscribeAsync(BaseAddress.AppendPath("ws"), subscription, ct).ConfigureAwait(false);
        }

        #endregion

        #region Book Ticker

        /// <inheritdoc />
        public async Task<WebSocketResult<UpdateSubscription>> SubscribeToBookTickerUpdatesAsync(string symbol, Action<DataEvent<WhiteBitBookTickerUpdate>> onMessage, CancellationToken ct = default)
        {
            var internalHandler = new Action<DateTime, string?, int, WhiteBitSocketUpdate<WhiteBitBookTickerUpdate[]>>((receiveTime, originalData, invocations, data) =>
            {
                DateTime? timestamp = data.Data!.Length > 0 ? data.Data.Max(x => x.DataTime) : null;
                if (timestamp != null)
                    UpdateTimeOffset(timestamp.Value);

                onMessage(
                    new DataEvent<WhiteBitBookTickerUpdate>(WhiteBitExchange.ExchangeName, data.Data!.First(), receiveTime, originalData)
                        .WithUpdateType(SocketUpdateType.Update)
                        .WithDataTimestamp(timestamp, GetTimeOffset())
                        .WithStreamId("bookTicker")
                        .WithSymbol(data.Data.First().Symbol)
                    );
            });

            var subscription = new WhiteBitSubscription<WhiteBitBookTickerUpdate[]>(_logger, this, "bookTicker", [symbol], internalHandler, false);
            return await SubscribeAsync(BaseAddress.AppendPath("ws"), subscription, ct).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<WebSocketResult<UpdateSubscription>> SubscribeToBookTickerUpdatesAsync(Action<DataEvent<WhiteBitBookTickerUpdate>> onMessage, CancellationToken ct = default)
        {
            var internalHandler = new Action<DateTime, string?, int, WhiteBitSocketUpdate<WhiteBitBookTickerUpdate[]>>((receiveTime, originalData, invocations, data) =>
            {
                DateTime? timestamp = data.Data!.Length > 0 ? data.Data.Max(x => x.DataTime) : null;
                if (timestamp != null)
                    UpdateTimeOffset(timestamp.Value);

                onMessage(
                    new DataEvent<WhiteBitBookTickerUpdate>(WhiteBitExchange.ExchangeName, data.Data!.First(), receiveTime, originalData)
                        .WithUpdateType(SocketUpdateType.Update)
                        .WithDataTimestamp(timestamp, GetTimeOffset())
                        .WithStreamId("bookTicker")
                        .WithSymbol(data.Data.First().Symbol)
                    );
            });

            var subscription = new WhiteBitSubscription<WhiteBitBookTickerUpdate[]>(_logger, this, "bookTicker", [], internalHandler, false);
            return await SubscribeAsync(BaseAddress.AppendPath("ws"), subscription, ct).ConfigureAwait(false);
        }

        #endregion
        
        #region Kline

        /// <inheritdoc />
        public async Task<QueryResult<WhiteBitKlineUpdate[]>> GetKlinesAsync(string symbol, KlineInterval interval, DateTime startTime, DateTime endTime, CancellationToken ct = default)
        {
            return await QueryAsync<WhiteBitKlineUpdate[]>(
                "candles_request",
                false,
                ct,
                symbol,
                DateTimeConverter.ConvertToSeconds(startTime),
                DateTimeConverter.ConvertToSeconds(endTime),
                (int)interval).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<WebSocketResult<UpdateSubscription>> SubscribeToKlineUpdatesAsync(string symbol, KlineInterval interval, Action<DataEvent<WhiteBitKlineUpdate[]>> onMessage, CancellationToken ct = default)
        {
            var subscription = new WhiteBitKlineSubscription(_logger, this, symbol, interval, onMessage);
            return await SubscribeAsync(BaseAddress.AppendPath("ws"), subscription, ct).ConfigureAwait(false);
        }

        #endregion

        #region Order book

        /// <inheritdoc />
        public async Task<QueryResult<WhiteBitOrderBook>> GetOrderBookAsync(string symbol, int depth, string? priceInterval = null, CancellationToken ct = default)
        {
            depth.ValidateIntBetween(nameof(depth), 0, 100);

            return await QueryAsync<WhiteBitOrderBook>(
                "depth_request",
                false,
                ct,
                symbol,
                depth,
                priceInterval ?? "0").ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<WebSocketResult<UpdateSubscription>> SubscribeToOrderBookUpdatesAsync(string symbol, int depth, Action<DataEvent<WhiteBitBookUpdate>> onMessage, CancellationToken ct = default)
        {
            depth.ValidateIntValues(nameof(depth), 1, 5, 10, 20, 30, 50, 100);

            var subscription = new WhiteBitBookSubscription(_logger, this, symbol, depth, onMessage);
            return await SubscribeAsync(BaseAddress.AppendPath("ws"), subscription, ct).ConfigureAwait(false);
        }

        #endregion

        #region Premium Index

        /// <inheritdoc />
        public async Task<WebSocketResult<UpdateSubscription>> SubscribeToPremiumIndexUpdatesAsync(Action<DataEvent<WhiteBitPremiumIndexUpdate[]>> onMessage, CancellationToken ct = default)
        {
            var internalHandler = new Action<DateTime, string?, int, WhiteBitSocketUpdate<WhiteBitPremiumIndexUpdate[]>>((receiveTime, originalData, invocations, data) =>
            {
                onMessage(
                    new DataEvent<WhiteBitPremiumIndexUpdate[]>(WhiteBitExchange.ExchangeName, data.Data!, receiveTime, originalData)
                        .WithUpdateType(SocketUpdateType.Update)
                        .WithStreamId("premiumIndex")
                    );
            });

            var subscription = new WhiteBitSubscription<WhiteBitPremiumIndexUpdate[]>(_logger, this, "premiumIndex", [], internalHandler, false);
            return await SubscribeAsync(BaseAddress.AppendPath("ws"), subscription, ct).ConfigureAwait(false);
        }

        #endregion

        #region Spot Balances

        /// <inheritdoc />
        public async Task<QueryResult<WhiteBitTradeBalance[]>> GetSpotBalancesAsync(CancellationToken ct = default)
        {
            var result = await QueryAsync<Dictionary<string, WhiteBitTradeBalance>>(
                "balanceSpot_request",
                true,
                ct).ConfigureAwait(false);

            if (!result.Success)
                return QueryResult.Fail<WhiteBitTradeBalance[]>(result);

            foreach (var item in result.Data)
                item.Value.Asset = item.Key;

            return QueryResult.Ok(result, result.Data.Values.ToArray());
        }

        /// <inheritdoc />
        public async Task<WebSocketResult<UpdateSubscription>> SubscribeToSpotBalanceUpdatesAsync(IEnumerable<string> assets, Action<DataEvent<Dictionary<string, WhiteBitTradeBalance>>> onMessage, CancellationToken ct = default)
        {
            var subscription = new WhiteBitSpotBalanceSubscription(_logger, this, assets.ToArray(), onMessage);
            return await SubscribeAsync(BaseAddress.AppendPath("ws"), subscription, ct).ConfigureAwait(false);
        }
        #endregion

        #region Margin Balances

        /// <inheritdoc />
        public async Task<QueryResult<WhiteBitMarginBalance[]>> GetMarginBalancesAsync(CancellationToken ct = default)
        {
            var result = await QueryAsync<Dictionary<string, WhiteBitMarginBalance>>(
                "balanceMargin_request",
                true,
                ct).ConfigureAwait(false);

            if (!result.Success)
                return QueryResult.Fail<WhiteBitMarginBalance[]>(result);

            foreach (var item in result.Data)
                item.Value.Asset = item.Key;

            return QueryResult.Ok(result, result.Data.Values.ToArray());
        }

        /// <inheritdoc />
        public async Task<WebSocketResult<UpdateSubscription>> SubscribeToMarginBalanceUpdatesAsync(IEnumerable<string> assets, Action<DataEvent<WhiteBitMarginBalance[]>> onMessage, CancellationToken ct = default)
        {
            var subscription = new WhiteBitMarginBalanceSubscription(_logger, this, assets.ToArray(), onMessage);
            return await SubscribeAsync(BaseAddress.AppendPath("ws"), subscription, ct).ConfigureAwait(false);
        }
        #endregion

        #region Open Orders

        /// <inheritdoc />
        public async Task<QueryResult<WhiteBitOrders>> GetOpenOrdersAsync(string symbol, int? limit = null, int? offset = null, CancellationToken ct = default)
        {
            return await QueryAsync<WhiteBitOrders>(
                "ordersPending_request",
                true,
                ct,
                symbol,
                limit ?? 0,
                offset ?? 100).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<WebSocketResult<UpdateSubscription>> SubscribeToOpenOrderUpdatesAsync(IEnumerable<string> symbols, Action<DataEvent<WhiteBitOrderUpdate>> onOrderMessage, Action<DataEvent<WhiteBitOtoOrderUpdate>>? onOtoOrdersMessage = null, CancellationToken ct = default)
        {
            var subscription = new WhiteBitOpenOrderSubscription(_logger, this, symbols.ToArray(), onOrderMessage, onOtoOrdersMessage);
            return await SubscribeAsync(BaseAddress.AppendPath("ws"), subscription, ct).ConfigureAwait(false);
        }
        #endregion

        #region Closed Orders

        /// <inheritdoc />
        public async Task<QueryResult<WhiteBitClosedOrders>> GetClosedOrdersAsync(string symbol, IEnumerable<OrderType>? orderTypes, int? limit = null, int? offset = null, CancellationToken ct = default)
        {
            return await QueryAsync<WhiteBitClosedOrders>(
                "ordersExecuted_request",
                true,
                ct,
                new Dictionary<string, object?>
                {
                    { "market", symbol },
                    { "order_types", orderTypes?.Select(x => (int)x).ToArray() }
                },
                limit ?? 0,
                offset ?? 100).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<WebSocketResult<UpdateSubscription>> SubscribeToClosedOrderUpdatesAsync(IEnumerable<string> symbols, ClosedOrderFilter filter, Action<DataEvent<WhiteBitClosedOrder[]>> onMessage, CancellationToken ct = default)
        {
            var subscription = new WhiteBitClosedOrderSubscription(_logger, this, symbols.ToArray(), (int)filter, onMessage);
            return await SubscribeAsync(BaseAddress.AppendPath("ws"), subscription, ct).ConfigureAwait(false);
        }
        #endregion

        #region User Trades

        /// <inheritdoc />
        public async Task<QueryResult<WhiteBitUserTrades>> GetUserTradesAsync(string symbol, int? limit = null, int? offset = null, CancellationToken ct = default)
        {
            return await QueryAsync<WhiteBitUserTrades>(
                "deals_request",
                true,
                ct,
                symbol,
                limit ?? 0,
                offset ?? 100).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<WebSocketResult<UpdateSubscription>> SubscribeToUserTradeUpdatesAsync(IEnumerable<string> symbols, Action<DataEvent<WhiteBitUserTradeUpdate>> onMessage, CancellationToken ct = default)
        {
            var subscription = new WhiteBitUserTradeSubscription(_logger, this, symbols.ToArray(), onMessage);
            return await SubscribeAsync(BaseAddress.AppendPath("ws"), subscription, ct).ConfigureAwait(false);
        }
        #endregion

        #region Positions

        /// <inheritdoc />
        public async Task<WebSocketResult<UpdateSubscription>> SubscribeToPositionUpdatesAsync(Action<DataEvent<WhiteBitPositionsUpdate>> onMessage, CancellationToken ct = default)
        {
            var internalHandler = new Action<DateTime, string?, int, WhiteBitSocketUpdate<WhiteBitPositionsUpdate>>((receiveTime, originalData, invocations, data) =>
            {
                DateTime? timestamp = data.Data!.Records.Length > 0 ? data.Data.Records.Max(x => x.UpdateTime) : null;
                if (timestamp != null)
                    UpdateTimeOffset(timestamp.Value);

                onMessage(
                    new DataEvent<WhiteBitPositionsUpdate>(WhiteBitExchange.ExchangeName, data.Data!, receiveTime, originalData)
                        .WithUpdateType(invocations == 1 ? SocketUpdateType.Snapshot : SocketUpdateType.Update)
                        .WithDataTimestamp(timestamp, GetTimeOffset())
                        .WithStreamId("positionsMargin")
                    );
            });

            var subscription = new WhiteBitSubscription<WhiteBitPositionsUpdate>(_logger, this, "positionsMargin", [], internalHandler, true);
            return await SubscribeAsync(BaseAddress.AppendPath("ws"), subscription, ct).ConfigureAwait(false);
        }
        #endregion

        #region Borrow

        /// <inheritdoc />
        public async Task<WebSocketResult<UpdateSubscription>> SubscribeToBorrowUpdatesAsync(Action<DataEvent<WhiteBitBorrow>> onMessage, CancellationToken ct = default)
        {
            var internalHandler = new Action<DateTime, string?, int, WhiteBitSocketUpdate<WhiteBitBorrow>>((receiveTime, originalData, invocations, data) =>
            {
                if (data.Data!.UpdateTime != null)
                    UpdateTimeOffset(data.Data.UpdateTime.Value);

                onMessage(
                    new DataEvent<WhiteBitBorrow>(WhiteBitExchange.ExchangeName, data.Data!, receiveTime, originalData)
                        .WithUpdateType(invocations == 1 ? SocketUpdateType.Snapshot : SocketUpdateType.Update)
                        .WithDataTimestamp(data.Data!.UpdateTime, GetTimeOffset())
                        .WithStreamId("borrowsMargin")
                    );
            });

            var subscription = new WhiteBitSubscription<WhiteBitBorrow>(_logger, this, "borrowsMargin", [], internalHandler, true);
            return await SubscribeAsync(BaseAddress.AppendPath("ws"), subscription, ct).ConfigureAwait(false);
        }
        #endregion

        #region Account Margin Position Events

        /// <inheritdoc />
        public async Task<WebSocketResult<UpdateSubscription>> SubscribeToAccountMarginPositionEventUpdatesAsync(Action<DataEvent<WhiteBitAccountMarginPositionUpdate>> onMessage, CancellationToken ct = default)
        {
            var internalHandler = new Action<DateTime, string?, int, WhiteBitSocketUpdate<WhiteBitAccountMarginPositionUpdate>>((receiveTime, originalData, invocations, data) =>
            {
                UpdateTimeOffset(data.Data!.PositionInfo.UpdateTime);

                onMessage(
                    new DataEvent<WhiteBitAccountMarginPositionUpdate>(WhiteBitExchange.ExchangeName, data.Data!, receiveTime, originalData)
                        .WithUpdateType(invocations == 1 ? SocketUpdateType.Snapshot : SocketUpdateType.Update)
                        .WithDataTimestamp(data.Data!.PositionInfo.UpdateTime, GetTimeOffset())
                        .WithStreamId("positionsAccountMargin")
                    );
            });

            var subscription = new WhiteBitSubscription<WhiteBitAccountMarginPositionUpdate>(_logger, this, "positionsAccountMargin", [], internalHandler, true);
            return await SubscribeAsync(BaseAddress.AppendPath("ws"), subscription, ct).ConfigureAwait(false);
        }
        #endregion

        #region Account Borrow Events

        /// <inheritdoc />
        public async Task<WebSocketResult<UpdateSubscription>> SubscribeToAccountBorrowEventUpdatesAsync(Action<DataEvent<WhiteBitAccountBorrowUpdate>> onMessage, CancellationToken ct = default)
        {
            var internalHandler = new Action<DateTime, string?, int, WhiteBitSocketUpdate<WhiteBitAccountBorrowUpdate>>((receiveTime, originalData, invocations, data) =>
            {
                if (data.Data!.BorrowInfo.UpdateTime != null)
                    UpdateTimeOffset(data.Data!.BorrowInfo.UpdateTime.Value);

                onMessage(
                    new DataEvent<WhiteBitAccountBorrowUpdate>(WhiteBitExchange.ExchangeName, data.Data!, receiveTime, originalData)
                        .WithUpdateType(invocations == 1 ? SocketUpdateType.Snapshot : SocketUpdateType.Update)
                        .WithDataTimestamp(data.Data!.BorrowInfo.UpdateTime, GetTimeOffset())
                        .WithStreamId("positionsAccountMargin")
                    );
            });

            var subscription = new WhiteBitSubscription<WhiteBitAccountBorrowUpdate>(_logger, this, "borrowsAccountMargin", [], internalHandler, true);
            return await SubscribeAsync(BaseAddress.AppendPath("ws"), subscription, ct).ConfigureAwait(false);
        }
        #endregion

        #region ADL Quantile

        /// <inheritdoc />
        public async Task<WebSocketResult<UpdateSubscription>> SubscribeToAdlQuantileUpdatesAsync(Action<DataEvent<WhiteBitAdlQuantileUpdate[]>> onMessage, CancellationToken ct = default)
        {
            var internalHandler = new Action<DateTime, string?, int, WhiteBitSocketUpdate<WhiteBitAdlQuantileUpdate[]>>((receiveTime, originalData, invocations, data) =>
            {
                onMessage(
                    new DataEvent<WhiteBitAdlQuantileUpdate[]>(WhiteBitExchange.ExchangeName, data.Data!, receiveTime, originalData)
                        .WithUpdateType(SocketUpdateType.Update)
                        .WithStreamId("ADLQuantile")
                    );
            });

            var subscription = new WhiteBitSubscription<WhiteBitAdlQuantileUpdate[]>(_logger, this, "ADLQuantile", [], internalHandler, true);
            return await SubscribeAsync(BaseAddress.AppendPath("ws"), subscription, ct).ConfigureAwait(false);
        }
        #endregion

        #region Place Spot Order
        public async Task<QueryResult<WhiteBitOrder>> PlaceSpotOrderAsync(
            string symbol,
            OrderSide side,
            NewOrderType type,
            decimal? quantity = null,
            decimal? quoteQuantity = null,
            decimal? price = null,
            bool? postOnly = null,
            bool? immediateOrCancel = null,
            decimal? triggerPrice = null,
            string? clientOrderId = null,
            SelfTradePreventionMode? stpMode = null,
            bool? rpi = null,
            CancellationToken ct = default
            )
        {
            var parameters = new Parameters(WhiteBitExchange._parameterSerializationSettings);
            parameters.Add("market", symbol);
            parameters.Add("side", side);
            parameters.Add("amount", quantity ?? quoteQuantity ?? 0);
            parameters.Add("price", price);
            parameters.Add("client_order_id", clientOrderId);
            parameters.Add("post_only", postOnly);
            parameters.Add("rpi", rpi);
            parameters.Add("activation_price", triggerPrice);
            parameters.Add("stp", stpMode);
            parameters.Add("rpi", rpi);

            string method;
            if (type == NewOrderType.Limit)
            {
                method = "order_limit_place";
            }
            else if (type == NewOrderType.Market)
            {
                // Buy market orders with base asset, stock endpoint
                // Buy market orders with quote asset, normal endpoint
                // Sell market orders with base asset, normal endpoint
                // Sell market orders with quote asset, normal endpoint
                if (side == OrderSide.Buy && quantity != null)
                    method = "order_market_stock_place";
                else
                    method = "order_market_place";
            }
            else if (type == NewOrderType.StopLimit)
            {
                method = "order_stop_limit_place";
            }
            else if (type == NewOrderType.StopMarket)
            {
                method = "order_stop_market_place";
            }
            else
            {
                throw new ArgumentException("Unknown path for order type");
            }

            var query = new WhiteBitQuery<WhiteBitOrder>(this, new WhiteBitSocketRequest
            {
                Id = ExchangeHelpers.NextId(),
                Method = method,
                Request = [parameters]
            }, true);

            var result = await QueryAsync(BaseAddress.AppendPath("ws"), query, ct).ConfigureAwait(false);
            if (!result.Success)
                return QueryResult.Fail<WhiteBitOrder>(result);

            return QueryResult.Ok(result, result.Data.Result);
        }

        #endregion

        #region Place Collateral Order

        /// <inheritdoc />
        public async Task<QueryResult<WhiteBitCollateralOrder>> PlaceCollateralOrderAsync(
            string symbol,
            OrderSide side,
            NewOrderType type,
            decimal? quantity = null,
            decimal? price = null,
            bool? postOnly = null,
            bool? immediateOrCancel = null,
            decimal? triggerPrice = null,
            string? clientOrderId = null,
            SelfTradePreventionMode? stpMode = null,
            PositionSide? positionSide = null,
            bool? reduceOnly = null,
            CancellationToken ct = default)
        {
            var parameters = new Parameters(WhiteBitExchange._parameterSerializationSettings);
            parameters.Add("market", symbol);
            parameters.Add("side", side);
            parameters.Add("amount", quantity);
            parameters.Add("price", price);
            parameters.Add("client_order_id", clientOrderId);
            parameters.Add("post_only", postOnly);
            parameters.Add("ioc", immediateOrCancel);
            parameters.Add("activation_price", triggerPrice);
            parameters.Add("stp", stpMode);
            parameters.Add("position_side", positionSide);
            parameters.Add("reduce_only", reduceOnly);

            string method;
            if (type == NewOrderType.Limit)
                method = "collateral_order_limit_place";
            else if (type == NewOrderType.Market)
                method = "collateral_order_market_place";
            else if (type == NewOrderType.StopLimit)
                method = "collateral_order_stop_limit_place";
            else if (type == NewOrderType.StopMarket)
                method = "collateral_order_stop_market_place";
            else
                throw new ArgumentException("Unknown path for order type");


            var query = new WhiteBitQuery<WhiteBitCollateralOrder>(this, new WhiteBitSocketRequest
            {
                Id = ExchangeHelpers.NextId(),
                Method = method,
                Request = [parameters]
            }, true);

            var result = await QueryAsync(BaseAddress.AppendPath("ws"), query, ct).ConfigureAwait(false);
            if (!result.Success)
                return QueryResult.Fail<WhiteBitCollateralOrder>(result);

            return QueryResult.Ok(result, result.Data.Result);
        }

        #endregion

        #region Set Collateral Tp Sl

        /// <inheritdoc />
        public async Task<QueryResult<WhiteBitTpSl>> SetCollateralTpSlAsync(
            string symbol,
            decimal? takeProfitPrice = null,
            decimal? stopLossPrice = null,
            PositionSide? positionSide = null,
            SelfTradePreventionMode? stpMode = null,
            CancellationToken ct = default)
        {
            var parameters = new Parameters(WhiteBitExchange._parameterSerializationSettings);
            parameters.Add("market", symbol);
            parameters.Add("take_profit_activation_price", takeProfitPrice);
            parameters.Add("stop_loss_activation_price", stopLossPrice);
            parameters.Add("stp", stpMode);
            parameters.Add("position_side", positionSide);

            var query = new WhiteBitQuery<WhiteBitTpSl>(this, new WhiteBitSocketRequest
            {
                Id = ExchangeHelpers.NextId(),
                Method = "collateral_order_tpsl_place",
                Request = [parameters]
            }, true);

            var result = await QueryAsync(BaseAddress.AppendPath("ws"), query, ct).ConfigureAwait(false);
            if (!result.Success)
                return QueryResult.Fail<WhiteBitTpSl>(result);

            return QueryResult.Ok(result, result.Data.Result);
        }

        #endregion

        #region Cancel Order

        /// <inheritdoc />
        public async Task<QueryResult<WhiteBitOrder>> CancelOrderAsync(string symbol, long? orderId = null, string? clientOrderId = null, CancellationToken ct = default)
        {
            var parameters = new Parameters(WhiteBitExchange._parameterSerializationSettings);
            parameters.Add("market", symbol);
            parameters.Add("order_id", orderId);
            parameters.Add("client_order_id", clientOrderId);

            var query = new WhiteBitQuery<WhiteBitOrder>(this, new WhiteBitSocketRequest
            {
                Id = ExchangeHelpers.NextId(),
                Method = "order_cancel",
                Request = [parameters]
            }, true);

            var result = await QueryAsync(BaseAddress.AppendPath("ws"), query, ct).ConfigureAwait(false);
            if (!result.Success)
                return QueryResult.Fail<WhiteBitOrder>(result);

            return QueryResult.Ok(result, result.Data.Result);
        }

        #endregion

        #region Cancel All Orders

        /// <inheritdoc />
        public async Task<QueryResult> CancelAllOrdersAsync(string? symbol = null, IEnumerable<OrderProductType>? orderProductTypes = null, CancellationToken ct = default)
        {
            var parameters = new Parameters(WhiteBitExchange._parameterSerializationSettings);
            parameters.Add("market", symbol);
            parameters.AddRaw("type", orderProductTypes?.Select(EnumConverter.GetString).ToArray());

            var query = new WhiteBitQuery<WhiteBitOrder>(this, new WhiteBitSocketRequest
            {
                Id = ExchangeHelpers.NextId(),
                Method = "order_cancel_all",
                Request = [parameters]
            }, true);

            var result = await QueryAsync(BaseAddress.AppendPath("ws"), query, ct).ConfigureAwait(false);
            if (!result.Success)
                return QueryResult.Fail(result);

            return QueryResult.Ok(result, result.Data.Result);
        }

        #endregion

        #region Edit Order

        /// <inheritdoc />
        public async Task<QueryResult<WhiteBitOrder>> EditOrderAsync(
            string symbol,
            long? orderId = null,
            string? clientOrderId = null,
            decimal? quantity = null,
            decimal? quoteQuantity = null,
            decimal? price = null, 
            decimal? triggerPrice = null,
            CancellationToken ct = default)
        {
            var parameters = new Parameters(WhiteBitExchange._parameterSerializationSettings);
            parameters.Add("order_id", orderId);
            parameters.Add("client_order_id", clientOrderId);
            parameters.Add("market", symbol);
            parameters.Add("amount", quantity);
            parameters.Add("total", quoteQuantity);
            parameters.Add("price", price);
            parameters.Add("activation_price", triggerPrice);
            var query = new WhiteBitQuery<WhiteBitOrder>(this, new WhiteBitSocketRequest
            {
                Id = ExchangeHelpers.NextId(),
                Method = "order_modify",
                Request = [parameters]
            }, true);

            var result = await QueryAsync(BaseAddress.AppendPath("ws"), query, ct).ConfigureAwait(false);
            if (!result.Success)
                return QueryResult.Fail<WhiteBitOrder>(result);

            return QueryResult.Ok(result, result.Data.Result);
        }

        #endregion


        private async Task<QueryResult<T>> QueryAsync<T>(string method, bool auth, CancellationToken ct, params object[] parameters)
        {
            var query = new WhiteBitQuery<T>(this, new WhiteBitSocketRequest
            {
                Id = ExchangeHelpers.NextId(),
                Method = method,
                Request = parameters
            }, auth);

            var result = await QueryAsync(BaseAddress.AppendPath("ws"), query, ct).ConfigureAwait(false);
            if (!result.Success)
                return QueryResult.Fail<T>(result);

            return QueryResult.Ok(result, result.Data.Result);
        }

        /// <inheritdoc />
        protected override async Task<Query?> GetAuthenticationRequestAsync(SocketConnection connection)
        {
            var token = await GetTokenAsync().ConfigureAwait(false);
            // Returning null here would assume the connection is authenticated without request
            // If token retrieval fails the next query will fail and correctly assume authentication failed,
            // which is what is expected.
            // Would be better to be able to return a fail response from this method without having to send a query
            // but that needs to updated in CryptoExchange.Net and would be a breaking change.
            // 
            //if (!token.Success)
            //    return null;

            return new WhiteBitQuery<WhiteBitSubscribeResponse>(this, new WhiteBitSocketRequest
            {
                Id = ExchangeHelpers.NextId(),
                Method = "authorize",
                Request = [
                    token.Data ?? string.Empty,
                    "public"
                    ]
            }, false);
        }

        private async Task<WebSocketResult<string>> GetTokenAsync()
        {
            if (ApiCredentials == null)
                return WebSocketResult.Fail<string>(Exchange, new NoApiCredentialsError());

            if (_tokenCache.TryGetValue(ApiCredentials.Key, out var token) && token.Expire > DateTime.UtcNow)
                return new WebSocketResult<string>(Exchange, token.Token, null);

            if (ClientOptions.Environment.Name == "UnitTest")
                return new WebSocketResult<string>(Exchange, "123", null);

            _logger.LogDebug("Requesting websocket token");
            using var restClient = new WhiteBitRestClient(x =>
            {
                x.ApiCredentials = ApiCredentials;
                x.Environment = ClientOptions.Environment;
                x.Proxy = ClientOptions.Proxy;
            });

            var result = await ((WhiteBitRestClientV4ApiAccount)restClient.V4Api.Account).GetWebsocketTokenAsync().ConfigureAwait(false);
            if (!result.Success)
            {
                _logger.LogWarning("Failed to retrieve websocket token: {Error}", result.Error);
                return WebSocketResult.Fail<string>(Exchange, result.Error!);
            }

            _tokenCache[ApiCredentials.Key] = new CachedToken { Token = result.Data, Expire = DateTime.UtcNow.AddSeconds(60) };
            return new WebSocketResult<string>(Exchange, result.Data, null);
        }

        private class CachedToken
        {
            public string Token { get; set; } = string.Empty;
            public DateTime Expire { get; set; }
        }

        /// <inheritdoc />
        public IWhiteBitSocketClientV4ApiShared SharedClient => _sharedApi.Value;
        /// <inheritdoc />
        public IWhiteBitSocketClientV4SharedApi SharedApi => _sharedApi.Value;

        /// <inheritdoc />
        public override string FormatSymbol(string baseAsset, string quoteAsset, TradingMode tradingMode, DateTime? deliverDate = null)
            => WhiteBitExchange.FormatSymbol(baseAsset, quoteAsset, tradingMode, deliverDate);
    }
}

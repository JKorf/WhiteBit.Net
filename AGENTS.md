# Working on WhiteBit.Net

Consumer guidance belongs to the [WhiteBit.Net skill](.claude/skills/whitebit-net/SKILL.md); [llms.txt](llms.txt) indexes its references. This file describes repository development.

## Layout and implementation

- [Public contracts](WhiteBit.Net/Interfaces/Clients) and [clients](WhiteBit.Net/Clients): V4 REST groups, socket queries/subscriptions, V1 compatibility, and V2 adapters.
- [Models/options](WhiteBit.Net/Objects), [enums](WhiteBit.Net/Enums), and [converters](WhiteBit.Net/Converters): wire models, configuration, enum mappings, and JSON serialization metadata.
- [DI extensions](WhiteBit.Net/ExtensionMethods), [order books](WhiteBit.Net/SymbolOrderBooks), [tests](WhiteBit.Net.UnitTests), and [examples](Examples/README.md).

Follow neighboring implementations for request construction, signing, validation, nullable annotations, cancellation, XML documentation, and result handling. Use `ConfigureAwait(false)` on library awaits as required by the analyzer. Update interfaces with implementations, models with their serialization metadata, and Shared API adapters with accurate capabilities and parameter options. Keep spot orders, collateral orders, socket requests, and subscriptions distinct. Preserve per-item errors in batch results. Update relevant request/response fixtures when endpoint behavior changes.

Preserve public compatibility across all declared target frameworks. Keep unrelated dependencies, release settings, and generated output outside focused changes.

## Build and test

Use the SDK selected by [CI](.github/workflows/dotnet.yml). From the repository root:

```powershell
dotnet restore WhiteBit.Net.sln
dotnet build WhiteBit.Net.sln --no-restore
dotnet test WhiteBit.Net.UnitTests/WhiteBit.Net.UnitTests.csproj --no-build --filter "FullyQualifiedName~AiExampleCompileTests"
```

Debug normally builds only `netstandard2.0` and `net11.0`. Validate every declared framework and the package with:

```powershell
dotnet build WhiteBit.Net/WhiteBit.Net.csproj -c Release -p:BuildAllFrameworks=true
dotnet pack WhiteBit.Net/WhiteBit.Net.csproj -c Release --no-build
```

`Documentation/AiExampleCompileTests.cs` compiles the standalone examples without executing their exchange operations. Run relevant fixture tests for implementation changes. Live REST/socket integration fixtures have their own execution gates; shared REST integration uses `ManualRun` or `INTEGRATION=1`. Do not enable live tests for documentation validation. Build [complete examples](Examples/Examples.sln) without running them; order-placement examples can change live account state when executed.

## Implementation conventions

REST and WebSocket clients expose `V4Api`. Route REST methods to the matching topic (`Account`, `Codes`, `CollateralTrading`, `Convert`, `ExchangeData`, `SubAccount`, `Trading`) where available.

- Use CRLF line endings.
- Use `IEnumerable<T>` for collection inputs and arrays (`T[]`) for collection outputs and model properties. Preserve existing public signatures.
- Use `SharedApi` for new shared capabilities. Preserve `SharedClient` compatibility. Verify capability support, trading modes and parameter rules against each native implementation.
- Register new wire types in [WhiteBitSourceGenerationContext](WhiteBit.Net/Converters/WhiteBitSourceGenerationContext.cs).
- Extend [RestRequestTests](WhiteBit.Net.UnitTests/RestRequestTests.cs) and the matching [endpoint fixtures](WhiteBit.Net.UnitTests/Endpoints/) when REST behavior changes.
- Test WebSocket queries in [SocketRequestTests](WhiteBit.Net.UnitTests/SocketRequestTests.cs) with the matching [request fixtures](WhiteBit.Net.UnitTests/Socket/).
- Extend [SocketSubscriptionTests](WhiteBit.Net.UnitTests/SocketSubscriptionTests.cs) and the matching [subscription fixtures](WhiteBit.Net.UnitTests/Subscriptions/) for stream changes.

## Naming

Use these terms for new public C# names when they describe the same concept. Preserve WhiteBit's exact field names and values in JSON mappings, requests, and XML documentation.

| WhiteBit term | Library term |
| --- | --- |
| Market or Instrument | Symbol |
| Currency | Asset |
| Amount or Size (when Size denotes a quantity) | Quantity |
| Chain | Network |
| Execution or Fill | Trade |
| Commission | Fee |

## Enums

- Use an enum for a bounded set of strings or integers that represent categories or states.
- Use `string` for open-ended network names in parameters and models. Preserve the exact spelling and casing because supported networks change frequently.
- Annotate the enum with `[JsonConverter(typeof(EnumConverter<ENUMTYPE>))]`, replacing `ENUMTYPE` with the enum's name.
- Map each member with `[Map("STRINGORINTVALUE")]`. Quote integer codes too, for example `[Map("1")]`.
- Write each member's XML summary as `["<c>JSONVALUE</c>"] VALUEDESCRIPTION`. Use the exact mapped value, including casing.

## Models

- Use `int` or `long` for whole numbers. Choose the type that covers the field's maximum range.
- Use `DateTime` for timestamps, including those encoded as integers.
- Use `decimal` for any numeric field that can have a fractional part, even when the API sends it as a JSON string.
- Use nullable annotations (`?`) for response properties that may be null, omitted, or empty. A count can usually be non-nullable because zero is a valid count. Use `decimal?` for `LastTradePrice` when no trade price is available, since zero would represent an actual price.
- Use `ArrayConverter<T>` when a JSON array represents a single C# object. Map each position with `[ArrayProperty(index)]`, as in [WhiteBitOrderBook.cs](WhiteBit.Net/Objects/Models/WhiteBitOrderBook.cs).
- Write each property's XML summary as `["<c>JSONVALUE</c>"] VALUEDESCRIPTION`, using the JSON field name for `JSONVALUE`.

## Endpoints

Keep API-wide serialization defaults in [WhiteBitExchange](WhiteBit.Net/WhiteBitExchange.cs). Build parameters with `new Parameters(WhiteBitExchange._parameterSerializationSettings)`. The defaults use decimals encoded as strings, numeric Unix seconds and insertion order.

Pass typed values directly to `parameters.Add`. Override serialization when adding a field only if its wire format differs from the applicable defaults.

Make optional API parameters nullable and default them to `null`. End every endpoint signature with `CancellationToken ct = default` and forward `ct` to the underlying call.

Keep parameters in this order, skipping groups that do not apply.

1. Symbol type or product category
2. Symbol
3. ID filters
4. Other value filters
5. Timestamp filters
6. Limit, offset, and other pagination filters
7. Cancellation token

Use `/// <inheritdoc />` on the concrete method. Document the REST interface method with the following template. Include one `<param>` per parameter in signature order, using the C# parameter name in `name` and the exact API field name in `<c>`.

```csharp
/// <summary>
/// ENDPOINT DESCRIPTION
/// <para>
/// Docs:<br />
/// <a href="ENDPOINTDOCUMENTATIONURL" /><br />
/// Endpoint:<br />
/// ENDPOINTMETHOD ENDPOINTPATH<br />
/// </para>
/// </summary>
/// <param name="type">["<c>JSONFIELDNAME</c>"] PARAMETERDESCRIPTION</param>
/// <param name="ct">Cancellation token</param>
```

For WebSocket requests and subscriptions, document the native operation or stream pattern in the endpoint block. Document callback parameters, cancellation and the returned subscription for streams.

## Documentation ownership

Keep API routing in `.claude/skills/whitebit-net/references/api-surfaces.md`, focused snippets in `references/usage.md`, and distinct operational considerations in `references/safety.md`. `SKILL.md` routes to those references, `CLAUDE.md` imports this file, and `llms.txt` is a concise link index.

The [project](WhiteBit.Net/WhiteBit.Net.csproj) packs `.claude/skills/**` under `skills/`, without appending `%(RecursiveDir)`. Validate local links/anchors and compile changed snippets/examples. Inspect the archive for exactly five skill files under `skills/whitebit-net/`, matching source bytes. Label repository-source/example links within the skill as checkout-only so packaged guidance remains usable independently.

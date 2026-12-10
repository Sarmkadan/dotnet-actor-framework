# AuthenticationMiddleware

A middleware component for the `dotnet-actor-framework` that handles authentication of incoming messages using token-based or whitelist-based authentication providers. It validates tokens or checks sender whitelists before allowing message processing to proceed.

## API

### `AuthenticationMiddleware`

The constructor for the middleware. Initializes a new instance with default or provided authentication providers.

## Sender identity

The middleware identifies the sender by its full actor path (`ActorRef.Path.ToString()`, for example `/user/alice/admin`), not by the last path segment. Two actors that share a leaf name under different parents, such as `/user/alice/admin` and `/user/attacker/admin`, are distinct senders.

Register and whitelist full paths:

```csharp
var tokens = new TokenAuthenticationProvider("token-from-config");
tokens.RegisterSender("/user/alice/admin", "token-from-config");

var whitelist = new WhitelistAuthenticationProvider("/user/alice/admin");
whitelist.AddSender("/user/bob/worker");
```

Bare names such as `admin` are rejected with an `ArgumentException` by `RegisterSender`, `AddSender`, and the `WhitelistAuthenticationProvider` constructor. Before this change, the middleware compared leaf names, so bare names registered earlier will no longer authenticate and must be changed to full paths.

Token comparison in `TokenAuthenticationProvider` uses `CryptographicOperations.FixedTimeEquals` over UTF-8 bytes.

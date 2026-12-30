using Grpc.Core;
using Grpc.Core.Interceptors;

namespace TiaUt.Agent.Host.Auth;

/// <summary>
/// Optional Bearer token interceptor for non-loopback LAN/CI deployments.
/// </summary>
public sealed class BearerAuthInterceptor : Interceptor
{
    private readonly string? _expectedToken;

    public BearerAuthInterceptor(string? expectedToken)
    {
        _expectedToken = string.IsNullOrWhiteSpace(expectedToken) ? null : expectedToken.Trim();
    }

    public override Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request,
        ServerCallContext context,
        UnaryServerMethod<TRequest, TResponse> continuation)
    {
        ValidateAuth(context);
        return continuation(request, context);
    }

    public override Task<TResponse> ClientStreamingServerHandler<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream,
        ServerCallContext context,
        ClientStreamingServerMethod<TRequest, TResponse> continuation)
    {
        ValidateAuth(context);
        return continuation(requestStream, context);
    }

    public override Task ServerStreamingServerHandler<TRequest, TResponse>(
        TRequest request,
        IServerStreamWriter<TResponse> responseStream,
        ServerCallContext context,
        ServerStreamingServerMethod<TRequest, TResponse> continuation)
    {
        ValidateAuth(context);
        return continuation(request, responseStream, context);
    }

    private void ValidateAuth(ServerCallContext context)
    {
        if (_expectedToken is null)
        {
            return;
        }

        var header = context.RequestHeaders.GetValue("authorization");
        if (string.IsNullOrWhiteSpace(header) ||
            !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Missing Bearer authorization token."));
        }

        var provided = header["Bearer ".Length..].Trim();
        if (!string.Equals(provided, _expectedToken, StringComparison.Ordinal))
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Invalid authorization token."));
        }
    }
}

namespace Respire.Networking;

/// <summary>
/// An endpoint that a connection allocates once and shares with every command it sends, so a
/// pending response stores one reference instead of copying a <see cref="RespireEndpoint"/>
/// value that only failure paths read.
/// </summary>
internal sealed class RespireEndpointReference(RespireEndpoint value)
{
    internal RespireEndpoint Value
    {
        get;
    } = value;
}

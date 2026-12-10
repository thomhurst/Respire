namespace Respire;

/// <summary>
/// Implemented by a client that sends each call to whichever member is active, such as a failover group's client.
/// </summary>
/// <remarks>
/// An integration that needs several calls to reach the same server, for example a lease that must be placed,
/// used and revoked on one deployment, pins a member once and sends every call of that operation through it.
/// </remarks>
internal interface IRespireMemberPinning
{
    /// <summary>Returns the active member, with this client's view applied, for one multi-call operation.</summary>
    IRespireClient PinMember();
}

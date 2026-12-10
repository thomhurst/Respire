namespace Respire;

/// <summary>Negotiation policy for RESP3 server maintenance notifications.</summary>
public enum RespireMaintenanceNotificationMode
{
    /// <summary>Do not request or act on maintenance notifications. Default except for known hosted services.</summary>
    Disabled,
    /// <summary>Request notifications on RESP3 command connections; tolerate unsupported servers. Default for Azure Managed Redis and Redis Cloud hosts.</summary>
    Auto,
    /// <summary>Require successful negotiation on command connections. RESP2 is not supported.</summary>
    Enabled,
}

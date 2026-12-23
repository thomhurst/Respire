namespace Respire.Internal;

internal static class ClusterScanCommandErrors
{
    // Metadata is optional. An ERR response carries no definitive support evidence,
    // regardless of a server fork's wording; retry the probe on a later page.
    internal static bool IsMetadataUnavailable(RespireServerException error)
        => IsDenied(error) || error.Code == RespireErrorCodes.Err;

    internal static bool IsDenied(RespireServerException error) => error.Code == RespireErrorCodes.NoPerm;
}

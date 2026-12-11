using System.Runtime.CompilerServices;
using Respire.Protocol;

namespace Respire.Commands;

/// <summary>Skips default interface calls that would box ordinary command values.</summary>
/// <remarks>Each marker test is a static readonly constant per command type, so the JIT removes the hook
/// call entirely for ordinary commands. A command that overrides an admission hook must implement
/// <see cref="ICustomAdmissionCommand"/>; one that carries a fence must implement <see cref="IMutationAdmissionCommand"/>.</remarks>
internal static class CommandDispatchAdmission<TCommand> where TCommand : struct, IRespCommand
{
    private static readonly bool CarriesFence = typeof(IMutationAdmissionCommand).IsAssignableFrom(typeof(TCommand));
    private static readonly bool IsProtocol = typeof(IConnectionProtocolCommand).IsAssignableFrom(typeof(TCommand));
    private static readonly bool ForwardsProtocol = typeof(IRespCommandWrapper).IsAssignableFrom(typeof(TCommand));
    private static readonly bool CustomAdmission = typeof(ICustomAdmissionCommand).IsAssignableFrom(typeof(TCommand));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ClientSideCacheCoordinator.MutationFence GetMutationFence(in TCommand command)
        => CarriesFence ? command.GetMutationFence() : default;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsConnectionProtocol(in TCommand command)
        => IsProtocol || ForwardsProtocol && command.IsConnectionProtocol;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ValidateAdmission(in TCommand command)
    {
        if (CustomAdmission)
        {
            command.ValidateAdmission();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void OnAccepted(in TCommand command)
    {
        if (CustomAdmission)
        {
            command.OnAccepted();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static CancellationToken GetResponseCancellationToken(in TCommand command, CancellationToken admissionToken)
        => CustomAdmission ? command.GetResponseCancellationToken(admissionToken) : admissionToken;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static CancellationToken GetRedirectCancellationToken(in TCommand command, CancellationToken callerToken)
        => CustomAdmission ? command.GetRedirectCancellationToken(callerToken) : callerToken;
}

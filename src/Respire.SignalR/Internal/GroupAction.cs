// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Respire.SignalR.Internal;

// The size of the enum is defined by the protocol. Do not change it. If you need more than 255 items,
// add an additional enum.
internal enum GroupAction : byte
{
    // These numbers are used by the protocol, do not change them and always use explicit assignment
    // when adding new items to this enum. 0 is intentionally omitted
    Add = 1,
    Remove = 2,

    // Respire extension, sent only on the user group channel. Servers without it reject the command and
    // do not acknowledge it, so the caller times out instead of reporting a move they did not apply.
    Move = 3,

    // Respire extension, sent only on the group management channel. It carries an array where every other
    // action carries the group name, so servers without it fail to read the command and do not acknowledge it.
    // Microsoft's backplane acknowledges an action number it does not know, so a new number alone is not enough.
    RemoveMany = 4,

    // Respire extensions, sent only on the user group channel. They change nothing: each server puts the names it
    // found in its acknowledgement. Servers without them reject the command and do not acknowledge it, so the caller
    // times out instead of returning a list without their connections.
    ListUsers = 5,
    ListGroups = 6,
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Respire.SignalR.Internal;

internal readonly struct RedisGroupCommand
{
    /// <summary>
    /// Gets the ID of the group command.
    /// </summary>
    public int Id
    {
        get;
    }

    /// <summary>
    /// Gets the name of the server that sent the command.
    /// </summary>
    public string ServerName
    {
        get;
    }

    /// <summary>
    /// Gets the action to be performed on the group.
    /// </summary>
    public GroupAction Action
    {
        get;
    }

    /// <summary>
    /// Gets the group on which the action is performed, or the source group of a move. Empty for
    /// <see cref="GroupAction.RemoveMany"/> and <see cref="GroupAction.ListUsers"/>, which use <see cref="GroupNames"/>,
    /// and for <see cref="GroupAction.ListGroups"/>.
    /// </summary>
    public string GroupName
    {
        get;
    }

    /// <summary>
    /// Gets the connection ID on the group management channel, or the user ID on the user group channel.
    /// Empty for <see cref="GroupAction.ListUsers"/>.
    /// </summary>
    public string Target
    {
        get;
    }

    /// <summary>
    /// Gets the group that a move adds connections to, or null for every other action.
    /// </summary>
    public string? DestinationGroupName
    {
        get;
    }

    /// <summary>
    /// Gets the groups that <see cref="GroupAction.RemoveMany"/> removes the connection from or
    /// <see cref="GroupAction.ListUsers"/> looks in, or null for every other action.
    /// </summary>
    public string[]? GroupNames
    {
        get;
    }

    public RedisGroupCommand(int id, string serverName, GroupAction action, string groupName, string target,
        string? destinationGroupName = null)
    {
        Id = id;
        ServerName = serverName;
        Action = action;
        GroupName = groupName;
        Target = target;
        DestinationGroupName = destinationGroupName;
    }

    /// <summary>
    /// Creates a <see cref="GroupAction.RemoveMany"/> command.
    /// </summary>
    public RedisGroupCommand(int id, string serverName, string[] groupNames, string connectionId)
        : this(id, serverName, GroupAction.RemoveMany, string.Empty, connectionId)
    {
        GroupNames = groupNames;
    }

    private RedisGroupCommand(int id, string serverName, string[] groupNames)
        : this(id, serverName, GroupAction.ListUsers, string.Empty, string.Empty)
    {
        GroupNames = groupNames;
    }

    /// <summary>
    /// Creates a <see cref="GroupAction.ListUsers"/> command.
    /// </summary>
    public static RedisGroupCommand ListUsers(int id, string serverName, string[] groupNames)
        => new(id, serverName, groupNames);

    /// <summary>
    /// Creates a <see cref="GroupAction.ListGroups"/> command.
    /// </summary>
    public static RedisGroupCommand ListGroups(int id, string serverName, string userId)
        => new(id, serverName, GroupAction.ListGroups, string.Empty, userId);
}

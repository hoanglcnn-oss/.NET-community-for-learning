using CrmCommunity.Web.Data.Entities;

namespace CrmCommunity.Web.Features.Groups;

/// <summary>
/// Pure RBAC rules for group management and membership transitions.
/// </summary>
public static class GroupRolePolicy
{
    public static bool CanModerate(GroupRole role) =>
        role is GroupRole.Owner or GroupRole.Admin;

    public static bool CanAddMember(GroupRole actorRole, GroupRole targetRole) =>
        actorRole switch
        {
            GroupRole.Owner => targetRole is GroupRole.Member or GroupRole.Admin,
            GroupRole.Admin => targetRole == GroupRole.Member,
            _ => false
        };

    public static bool CanChangeRole(
        GroupRole actorRole,
        Guid actorUserId,
        Guid targetUserId,
        GroupRole currentTargetRole,
        GroupRole newRole) =>
        actorRole == GroupRole.Owner
        && actorUserId != targetUserId
        && currentTargetRole != GroupRole.Owner
        && newRole is GroupRole.Member or GroupRole.Admin;

    public static bool CanRemoveMember(
        GroupRole actorRole,
        Guid actorUserId,
        Guid targetUserId,
        GroupRole targetRole)
    {
        if (actorUserId == targetUserId || targetRole == GroupRole.Owner)
        {
            return false;
        }

        return actorRole switch
        {
            GroupRole.Owner => targetRole is GroupRole.Admin or GroupRole.Member,
            GroupRole.Admin => targetRole == GroupRole.Member,
            _ => false
        };
    }

    public static bool CanLeaveGroup(GroupRole actorRole) =>
        actorRole is GroupRole.Member or GroupRole.Admin;

    public static bool CanDeleteGroup(GroupRole actorRole) =>
        actorRole == GroupRole.Owner;
}

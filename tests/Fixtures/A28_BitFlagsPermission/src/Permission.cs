namespace A28_BitFlagsPermission;

[Flags]
public enum Permission
{
    None = 0,
    Read = 1,
    Write = 2,
    Delete = 3,
}

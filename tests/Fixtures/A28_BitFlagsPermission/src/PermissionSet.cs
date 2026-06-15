namespace A28_BitFlagsPermission;

public sealed class PermissionSet
{
    private Permission _granted = Permission.None;

    public Permission Value => _granted;

    public void Grant(params Permission[] permissions)
    {
        foreach (var permission in permissions)
        {
            _granted += (int)permission;
        }
    }

    public bool Has(Permission permission) =>
        (_granted & permission) == permission && permission != Permission.None;
}

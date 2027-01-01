namespace Sunder.Runtime.Contracts;

[Flags]
public enum PackageHostRoles
{
    None = 0,
    App = 1,
    Runtime = 2,
    Ui = 4,
}

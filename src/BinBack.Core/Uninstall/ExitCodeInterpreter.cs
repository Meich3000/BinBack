namespace BinBack.Core.Uninstall;

/// <summary>
/// Exit codes of uninstallers as additional information only (spec §7.2 step 5): whether the program is gone is decided
/// solely by its uninstall entry. Windows Installer codes: 0/3010/1641 success (3010/1641 with reboot), 1602 cancelled
/// by the user, 1605 product unknown in this context (no success). EXE uninstallers are not standardized; the same
/// interpretation is applied as a hint.
/// </summary>
public static class ExitCodeInterpreter
{
    public const int Success = 0;
    public const int SuccessRebootRequired = 3010;
    public const int SuccessRebootInitiated = 1641;
    public const int UserCancelled = 1602;
    public const int UnknownProduct = 1605;

    public static bool IsSuccess(int? code) => code is Success or SuccessRebootRequired or SuccessRebootInitiated;

    public static bool RequiresReboot(int? code) => code is SuccessRebootRequired or SuccessRebootInitiated;

    public static bool IsCancelled(int? code) => code is UserCancelled;

    public static bool IsUnknownProduct(int? code) => code is UnknownProduct;
}

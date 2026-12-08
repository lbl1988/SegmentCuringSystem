namespace HydraulicMonitor.Contracts.Auth;

/// <summary>
/// 用户角色（规格书 9.1 角色权限矩阵）。
/// </summary>
public enum UserRole
{
    /// <summary>操作员：查看/确认/导出，无阈值下发与用户管理。</summary>
    Operator = 0,

    /// <summary>工程师：在操作员基础上可加阈值下发与归档。</summary>
    Engineer = 1,

    /// <summary>管理员：在工程师基础上可加用户管理/重置密码。</summary>
    Admin = 2,
}

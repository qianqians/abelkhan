namespace consts;

/// <summary>
/// 全栈测试工程专用的测试后台协议方法名（对应 proto/fullstack_test.proto）。
/// 只在 <c>abelkhan/tests/FullStackTest/Logic</c> 的 GameService 里注册 handler。
/// </summary>
public partial class Consts
{
    public const string FullstackTestWhoAmI = "fullstack_test_who_am_i";
    public const string FullstackTestSetLevel = "fullstack_test_set_level";
    public const string FullstackTestMigrate = "fullstack_test_migrate";
}

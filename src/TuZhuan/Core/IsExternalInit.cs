// .NET Framework 4.8 没有 IsExternalInit 类型，C# 的 init 访问器与 record 编译需要它作为 modreq。
// 这只是编译期占位（官方推荐的最小 shim），无任何运行时逻辑。
namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit
    {
    }
}

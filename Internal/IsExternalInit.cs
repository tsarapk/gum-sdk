#if NETSTANDARD2_1
namespace System.Runtime.CompilerServices;

/// <summary>Нужен компилятору для record и init в netstandard2.1 (Unity).</summary>
internal static class IsExternalInit;
#endif

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace RimTransAI.Loading;

/// <summary>
/// 代码生成 def 的静态发现器（§6 口径豁免的辅助）：反编译产物不可行，改从 Assembly-CSharp 的
/// IL 字符串常量里收集可能的 defName。用于把官方语料里「XML 中不存在、但程序集提到」的键归类为
/// 代码生成 def，而不是引擎缺失。只读元数据，不执行游戏代码。
/// </summary>
public static class CodeDefDiscovery
{
    private const int MaxNameLength = 64;

    /// <summary>收集程序集内所有形似 defName 的字符串常量（去重、按 Ordinal 排序）。</summary>
    public static IReadOnlyList<string> Discover(string assemblyPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assemblyPath);
        if (!File.Exists(assemblyPath)) return [];

        using var assembly = AssemblyDefinition.ReadAssembly(assemblyPath);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var module in assembly.Modules)
        foreach (var type in module.GetTypes())
        foreach (var method in type.Methods)
        {
            if (!method.HasBody) continue;
            foreach (var instruction in method.Body.Instructions)
            {
                if (instruction.OpCode != OpCodes.Ldstr) continue;
                if (instruction.Operand is string text && LooksLikeDefName(text)) names.Add(text);
            }
        }
        return names.OrderBy(n => n, StringComparer.Ordinal).ToArray();
    }

    /// <summary>defName 形似判定：1–64 个 ASCII 字母/数字/下划线，且不含空白与标点。</summary>
    public static bool LooksLikeDefName(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxNameLength) return false;
        var hasLetter = false;
        foreach (var ch in value)
        {
            var ok = ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_';
            if (!ok) return false;
            hasLetter |= char.IsAsciiLetter(ch);
        }
        return hasLetter;
    }
}

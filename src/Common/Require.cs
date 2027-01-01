using System;
using System.Reflection;
using HarmonyLib;

namespace CRC3D3_EngineTweaks.Common;

/// <summary>Finds what an update of the game or of Unity may have removed. Fails at once then, and says what is missing.</summary>
internal static class Require
{
    /// <summary>The parameters are only needed if there are several methods of that name.</summary>
    public static MethodInfo Method(Type type, string name, params Type[] parameters) =>
        AccessTools.DeclaredMethod(type, name, parameters.Length == 0 ? null : parameters) ?? throw new MissingMethodException(type.Name, name);

    public static FieldInfo Field(Type type, string name) => AccessTools.Field(type, name) ?? throw new MissingFieldException(type.Name, name);

    public static PropertyInfo Property(Type type, string name) => AccessTools.Property(type, name) ?? throw new MissingMemberException(type.Name, name);
}

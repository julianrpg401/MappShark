using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;

namespace MappShark.Internal;

/// <summary>
/// Value conversions used by the reflection fallback. They mirror the C# implicit conversions the source
/// generator relies on (<c>Compilation.ClassifyConversion(...).IsImplicit</c>), so both paths map the same
/// property pairs:
/// <list type="bullet">
/// <item>reference / boxing / identity conversions (<see cref="Type.IsAssignableFrom"/>),</item>
/// <item>implicit numeric conversions (<c>int → long</c>, <c>float → double</c>, <c>char → int</c>, …),</item>
/// <item>user-defined <c>implicit operator</c>s (e.g. <c>DateTime → DateTimeOffset</c>),</item>
/// <item>their nullable forms: <c>T → U?</c>, and <c>T? → U</c> where <c>null</c> becomes <c>default(U)</c>.</item>
/// </list>
/// </summary>
internal static class ScalarConversions
{
    private static readonly Func<object?, object?> Identity = static value => value;

    private static readonly ConcurrentDictionary<(Type Source, Type Destination), Func<object?, object?>?> Cache = new();

    // C# spec §10.2.3 (implicit numeric conversions).
    private static readonly Dictionary<Type, Type[]> ImplicitNumeric = new()
    {
        [typeof(sbyte)] = new[] { typeof(short), typeof(int), typeof(long), typeof(float), typeof(double), typeof(decimal) },
        [typeof(byte)] = new[] { typeof(short), typeof(ushort), typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal) },
        [typeof(short)] = new[] { typeof(int), typeof(long), typeof(float), typeof(double), typeof(decimal) },
        [typeof(ushort)] = new[] { typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal) },
        [typeof(int)] = new[] { typeof(long), typeof(float), typeof(double), typeof(decimal) },
        [typeof(uint)] = new[] { typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal) },
        [typeof(long)] = new[] { typeof(float), typeof(double), typeof(decimal) },
        [typeof(ulong)] = new[] { typeof(float), typeof(double), typeof(decimal) },
        [typeof(char)] = new[] { typeof(ushort), typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal) },
        [typeof(float)] = new[] { typeof(double) },
    };

    /// <summary>
    /// Returns a converter from <paramref name="sourceType"/> to <paramref name="destinationType"/> when an implicit
    /// conversion exists; otherwise <c>false</c>. Converters are cached per type pair.
    /// </summary>
    public static bool TryGet(Type sourceType, Type destinationType, out Func<object?, object?> converter)
    {
        converter = Cache.GetOrAdd((sourceType, destinationType), static key => Build(key.Source, key.Destination))!;
        return converter is not null;
    }

    private static Func<object?, object?>? Build(Type sourceType, Type destinationType)
    {
        if (destinationType.IsAssignableFrom(sourceType))
            return Identity;

        var sourceUnderlying = Nullable.GetUnderlyingType(sourceType);
        var destinationUnderlying = Nullable.GetUnderlyingType(destinationType);
        var source = sourceUnderlying ?? sourceType;
        var destination = destinationUnderlying ?? destinationType;

        Func<object, object?>? core = null;
        if (destination.IsAssignableFrom(source))
        {
            // A non-null Nullable<T> is boxed as T, so the value passes through unchanged.
            core = static value => value;
        }
        else if (ImplicitNumeric.TryGetValue(source, out var targets) && Array.IndexOf(targets, destination) >= 0)
        {
            core = value => Convert.ChangeType(value is char c ? (int)c : value, destination, CultureInfo.InvariantCulture);
        }
        else if (FindImplicitOperator(source, destination) is { } implicitOperator)
        {
            core = value => implicitOperator.Invoke(null, new[] { value });
        }

        if (core is null)
            return null;

        // null source (reference type or empty Nullable<T>): null for nullable/reference destinations,
        // default(T) for non-nullable value types — the same as generated code using GetValueOrDefault().
        var nullResult = destinationType.IsValueType && destinationUnderlying is null
            ? Activator.CreateInstance(destinationType)
            : null;

        return value => value is null ? nullResult : core(value);
    }

    private static MethodInfo? FindImplicitOperator(Type source, Type destination)
        => source.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Concat(destination.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .FirstOrDefault(method =>
                method.Name == "op_Implicit"
                && method.ReturnType == destination
                && method.GetParameters() is { Length: 1 } parameters
                && parameters[0].ParameterType.IsAssignableFrom(source));
}

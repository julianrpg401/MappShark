using System;
using System.ComponentModel;

namespace MappShark.Internal;

/// <summary>
/// Per-thread nesting counter that turns runaway recursion (an object graph with a cycle, such as
/// <c>order.Customer.Orders[0] == order</c>) into a catchable <see cref="InvalidOperationException"/>
/// instead of a process-terminating <see cref="StackOverflowException"/>.
/// </summary>
/// <remarks>
/// Infrastructure for generated code: the source generator only wraps mappers of type pairs that can reach
/// themselves through nested mappings, so acyclic models pay nothing. The reflection fallback guards every
/// nested mapping. The limit is <see cref="Mapper.MaxDepth"/>.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class MappingDepth
{
    [ThreadStatic]
    private static int _depth;

    /// <summary>Enters one nesting level; returns false (without entering) when <see cref="Mapper.MaxDepth"/> is reached.</summary>
    public static bool TryEnter()
    {
        if (_depth >= Mapper.MaxDepth)
            return false;

        _depth++;
        return true;
    }

    /// <summary>Leaves a level entered with <see cref="TryEnter"/>.</summary>
    public static void Exit() => _depth--;

    /// <summary>Throws the exception reported when <see cref="Mapper.MaxDepth"/> is exceeded.</summary>
    public static void ThrowMaxDepthExceeded(Type sourceType, Type destinationType)
        => throw new InvalidOperationException(
            $"Maximum mapping depth of {Mapper.MaxDepth} exceeded while mapping '{sourceType.FullName}' to '{destinationType.FullName}'. " +
            "The source object graph most likely contains a cycle (a back-reference such as Order.Customer.Orders). " +
            "Exclude the back-reference with [MapIgnore] on the source or destination property, " +
            "or raise Mapper.MaxDepth if the graph is legitimately this deep.");
}

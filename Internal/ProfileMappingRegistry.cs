using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;

namespace MappShark.Internal;

/// <summary>
/// Stores ForMember delegate overrides registered by <see cref="MappSharkProfile"/> subclasses.
/// Populated at startup via <see cref="MappShark.Mapper.UseProfile{TProfile}()"/>.
/// Queried by <see cref="ReflectionMapperFactory{TSource,TDestination}"/> on each reflection-based mapping.
/// </summary>
internal static class ProfileMappingRegistry
{
    private static readonly object WriteLock = new();

    // Key: (TSource, TDest). Value: immutable snapshot (copy-on-write) with one entry per destination property.
    // Readers never lock and never observe an array that is being modified.
    private static readonly ConcurrentDictionary<TypePairKey, ProfileOverride[]> Overrides = new();

    // Profile types already applied through Mapper.UseProfile<TProfile>().
    private static readonly ConcurrentDictionary<Type, bool> AppliedProfiles = new();

    private static volatile int _version;

    /// <summary>
    /// Incremented on every <see cref="Register{TSource,TDest,TMember}"/> call.
    /// Used by <see cref="ReflectionMapperFactory{TSource,TDestination}"/> to detect stale caches.
    /// </summary>
    internal static int Version => _version;

    /// <summary>
    /// Registers a ForMember override. Called by <see cref="MapConfiguration{TSource,TDestination}.ForMember{TMember}"/>.
    /// Registering the same destination property again replaces the previous resolver, so constructing a profile
    /// several times (repeated <c>UseProfile</c> calls, DI creating it per scope) never accumulates duplicates.
    /// </summary>
    internal static void Register<TSource, TDest, TMember>(string propertyName, Func<TSource, TMember> resolver)
    {
        if (string.IsNullOrEmpty(propertyName))
            throw new ArgumentException("Property name must not be null or empty.", nameof(propertyName));

        var key = new TypePairKey(typeof(TSource), typeof(TDest));
        var entry = new ProfileOverride(propertyName, src => resolver((TSource)src));

        lock (WriteLock)
        {
            var current = Overrides.TryGetValue(key, out var existing) ? existing : Array.Empty<ProfileOverride>();
            var index = Array.FindIndex(current, o => string.Equals(o.PropertyName, propertyName, StringComparison.Ordinal));

            ProfileOverride[] updated;
            if (index >= 0)
            {
                updated = (ProfileOverride[])current.Clone();
                updated[index] = entry;
            }
            else
            {
                updated = new ProfileOverride[current.Length + 1];
                Array.Copy(current, updated, current.Length);
                updated[current.Length] = entry;
            }

            Overrides[key] = updated;
        }

        System.Threading.Interlocked.Increment(ref _version);
    }

    /// <summary>
    /// Returns the registered ForMember overrides for the given pair (an immutable snapshot), or <c>null</c> if none.
    /// </summary>
    internal static IReadOnlyList<ProfileOverride>? GetOverrides(Type source, Type dest)
        => Overrides.TryGetValue(new TypePairKey(source, dest), out var snapshot) ? snapshot : null;

    /// <summary>True when <paramref name="profileType"/> was already applied by <c>Mapper.UseProfile</c>.</summary>
    internal static bool IsProfileApplied(Type profileType) => AppliedProfiles.ContainsKey(profileType);

    internal static void MarkProfileApplied(Type profileType) => AppliedProfiles.TryAdd(profileType, true);

    private readonly struct TypePairKey : IEquatable<TypePairKey>
    {
        private readonly Type _source;
        private readonly Type _dest;

        public TypePairKey(Type source, Type dest)
        {
            _source = source;
            _dest = dest;
        }

        public bool Equals(TypePairKey other) =>
            _source == other._source && _dest == other._dest;

        public override bool Equals(object? obj) =>
            obj is TypePairKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                return (_source.GetHashCode() * 397) ^ _dest.GetHashCode();
            }
        }
    }
}

/// <summary>A single ForMember override entry: destination property name + untyped resolver.</summary>
internal readonly struct ProfileOverride
{
    public ProfileOverride(string propertyName, Func<object, object?> resolver)
    {
        PropertyName = propertyName;
        Resolver = resolver;
    }

    /// <summary>The destination property name this override targets.</summary>
    public string PropertyName { get; }

    /// <summary>Delegate that receives the source object (as <see cref="object"/>) and returns the mapped value.</summary>
    public Func<object, object?> Resolver { get; }
}

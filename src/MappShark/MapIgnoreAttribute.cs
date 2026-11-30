using System;

namespace MappShark;

/// <summary>
/// Excludes a property from automatic mapping. The property is never written when its type is the
/// destination, and never read when its type is the source — regardless of name matches,
/// <see cref="MapFromAttribute"/>, <see cref="MapToAttribute"/> or <see cref="MapIndexAttribute"/>.
/// </summary>
/// <remarks>
/// <para>
/// Use it on members that must not be populated from input models (over-posting protection, e.g.
/// <c>IsAdmin</c>, <c>PasswordHash</c>, audit fields) or must not leak into output models.
/// </para>
/// <para>
/// Combining it with an explicit mapping of the same property (<see cref="MapIndexAttribute"/>, a
/// <see cref="MapFromAttribute"/>/<see cref="MapToAttribute"/> that references it, or a profile
/// <c>ForMember</c> that targets it) is build error MSP021. A <c>ForMember</c> resolver can still read an
/// ignored source property explicitly (e.g. <c>src =&gt; src.Id</c>).
/// </para>
/// <para>On a positional record parameter, the constructor receives <c>default</c> for it.</para>
/// </remarks>
/// <example>
/// <code>
/// public class UserEntity
/// {
///     public string Email { get; set; } = string.Empty;
///
///     [MapIgnore] public bool IsAdmin { get; set; }        // never set from a DTO
///     [MapIgnore] public string PasswordHash { get; set; } = string.Empty; // never copied to a DTO
/// }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = false, Inherited = true)]
public sealed class MapIgnoreAttribute : Attribute
{
}

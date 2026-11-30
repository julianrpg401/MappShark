namespace MappShark;

/// <summary>
/// Base class for organizing mapping registrations into profiles.
/// Inherit from this class and call <see cref="CreateMap{TSource, TDestination}"/> in the constructor.
/// The source generator discovers profiles in the same compilation and generates mappers for all registered pairs.
/// Chain <see cref="IMapConfiguration{TSource,TDestination}.ForMember{TMember}"/> to define custom property
/// mappings using lambda expressions — including nested paths and computed values.
/// </summary>
/// <example>
/// <code>
/// public class PostProfile : MappSharkProfile
/// {
///     public PostProfile()
///     {
///         CreateMap&lt;PostEntity, PostDto&gt;()
///             .ForMember(dto => dto.AuthorUserName, src => src.User.UserName)
///             .ForMember(dto => dto.VoteCount,      src => src.PostVotes!.Count(v => v.IsRelevant));
///     }
/// }
/// </code>
/// </example>
public abstract class MappSharkProfile
{
    /// <summary>
    /// Registers a mapping pair for source generator discovery and returns a fluent configuration
    /// builder for chaining <see cref="IMapConfiguration{TSource,TDestination}.ForMember{TMember}"/> overrides.
    /// </summary>
    protected IMapConfiguration<TSource, TDestination> CreateMap<TSource, TDestination>()
        => new MapConfiguration<TSource, TDestination>();
}

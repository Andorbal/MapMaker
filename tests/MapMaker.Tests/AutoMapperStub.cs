namespace MapMaker.Tests;

/// <summary>A minimal copy of AutoMapper's configuration API so imports bind like they do in real projects.</summary>
public static class AutoMapperStub
{
    public const string Source = """
        using System;
        using System.Linq;
        using System.Linq.Expressions;

        namespace AutoMapper
        {
            public class ResolutionContext { public IRuntimeMapper Mapper { get; } = null!; }
            public interface IRuntimeMapper { TDestination Map<TDestination>(object source); }
            public class Profile
            {
                public bool AllowNullCollections { get; set; }
                protected IMappingExpression<TSource, TDestination> CreateMap<TSource, TDestination>() => null!;
            }
            public interface IMappingExpression<TSource, TDestination>
            {
                IMappingExpression<TSource, TDestination> ForMember<TMember>(Expression<Func<TDestination, TMember>> destinationMember, Action<IMemberConfigurationExpression<TSource, TDestination, TMember>> memberOptions);
                IMappingExpression<TSource, TDestination> ForMember(string name, Action<IMemberConfigurationExpression<TSource, TDestination, object>> memberOptions);
                IMappingExpression<TSource, TDestination> ForPath<TMember>(Expression<Func<TDestination, TMember>> destinationMember, Action<IPathConfigurationExpression<TSource, TDestination, TMember>> memberOptions);
                IMappingExpression<TDestination, TSource> ReverseMap();
                IMappingExpression<TSource, TDestination> BeforeMap(Action<TSource, TDestination> action);
                IMappingExpression<TSource, TDestination> AfterMap(Action<TSource, TDestination> action);
                IMappingExpression<TSource, TDestination> AfterMap(Action<TSource, TDestination, ResolutionContext> action);
                IMappingExpression<TSource, TDestination> ConstructUsing(Func<TSource, TDestination> ctor);
                void ConvertUsing(Func<TSource, TDestination> converter);
                void ConvertUsing<TConverter>();
                IMappingExpression<TSource, TDestination> Include<TOtherSource, TOtherDestination>() where TOtherSource : TSource where TOtherDestination : TDestination;
                IMappingExpression<TSource, TDestination> IncludeBase<TBaseSource, TBaseDestination>();
                IMappingExpression<TSource, TDestination> IncludeMembers(params Expression<Func<TSource, object>>[] members);
                IMappingExpression<TSource, TDestination> PreserveReferences();
                IMappingExpression<TSource, TDestination> MaxDepth(int depth);
                IMappingExpression<TSource, TDestination> ForAllOtherMembers(Action<IMemberConfigurationExpression<TSource, TDestination, object>> memberOptions);
                IMappingExpression<TSource, TDestination> AddTransform<TValue>(Expression<Func<TValue, TValue>> transformer);
            }
            public interface IMemberConfigurationExpression<TSource, TDestination, TMember>
            {
                void MapFrom<TSourceMember>(Expression<Func<TSource, TSourceMember>> mapExpression);
                void MapFrom<TResult>(Func<TSource, TDestination, TResult> mappingFunction);
                void MapFrom<TResult>(Func<TSource, TDestination, TMember, ResolutionContext, TResult> mappingFunction);
                void MapFrom(string sourceMemberName);
                void MapFrom<TValueResolver>() where TValueResolver : new();
                void Ignore();
                void Condition(Func<TSource, bool> condition);
                void Condition(Func<TSource, TDestination, TMember, bool> condition);
                void PreCondition(Func<TSource, bool> condition);
                void NullSubstitute(object nullSubstitute);
                void UseDestinationValue();
            }
            public interface IPathConfigurationExpression<TSource, TDestination, TMember>
            {
                void MapFrom<TSourceMember>(Expression<Func<TSource, TSourceMember>> sourceMember);
                void Ignore();
            }
            public interface IMapper
            {
                TDestination Map<TDestination>(object source);
                TDestination Map<TSource, TDestination>(TSource source, TDestination destination);
                object ConfigurationProvider { get; }
            }
        }

        namespace AutoMapper.QueryableExtensions
        {
            using System.Linq;

            // As in AutoMapper: declared on the non-generic IQueryable.
            public static class Extensions
            {
                public static IQueryable<TDestination> ProjectTo<TDestination>(this IQueryable source, object configuration) => null!;
            }
        }
        """;
}

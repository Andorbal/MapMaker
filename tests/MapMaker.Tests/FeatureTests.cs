using MapMaker.Engine;

namespace MapMaker.Tests;

public class FeatureTests(ITestOutputHelper output)
{
    private Run Dump(Run run)
    {
        output.WriteLine(run.AllGenerated);
        foreach (var d in run.Result.Diagnostics) output.WriteLine(d.ToString());
        return run;
    }

    private static string Config(string maps, string? extra = null) => $$"""
        {
          "namespace": "Demo",
          {{extra ?? ""}}
          "mappers": [ { "class": "Mapper", "maps": [ {{maps}} ] } ]
        }
        """;

    [Fact]
    public void Records_constructors_init_and_required_members()
    {
        const string source = """
            using System.Collections.Generic;
            namespace Demo
            {
                public class Person { public string First { get; set; } = ""; public string Last { get; set; } = ""; public int Age { get; set; } public List<string> Tags { get; set; } = new(); }
                public record PersonDto(string First, string Last)
                {
                    public required int Age { get; init; }
                    public IReadOnlyList<string> Tags { get; init; } = [];
                }
                public sealed class Holder { public string First { get; } public Holder(string first) { First = first; } }
                public static class Scenario
                {
                    public static string Run()
                    {
                        var dto = new Person { First = "Ada", Last = "Lovelace", Age = 36, Tags = ["math"] }.ToPersonDto();
                        var holder = new Person { First = "X" }.ToHolder();
                        return $"{dto.First} {dto.Last} {dto.Age} {dto.Tags[0]} {holder.First}";
                    }
                }
            }
            """;
        var run = Dump(Harness.Generate(source, Config("""
            { "source": "Demo.Person", "destination": "Demo.PersonDto" },
            { "source": "Demo.Person", "destination": "Demo.Holder" }
            """)));
        run.AssertClean();
        Assert.Contains("new PersonDto(source.First, source.Last)", run.File("Mapper.g.cs"));
        Assert.Equal("Ada Lovelace 36 math X", run.Scenario());
    }

    private const string HookDomain = """
        using System;
        namespace Demo
        {
            public class User { public string First { get; set; } = ""; public string Last { get; set; } = ""; public string Email { get; set; } = ""; public bool Active { get; set; } }
            public class UserDto
            {
                public string FullName { get; set; } = "";
                public string Email { get; set; } = "";
                public string Log { get; set; } = "";
            }
            public class Money { public decimal Amount { get; set; } }
            public static class Scenario
            {
                public static string Run()
                {
                    var a = new User { First = "Ada", Last = "L", Email = "a@x", Active = true }.ToUserDto();
                    var b = new User { First = "Bob", Last = "M", Email = "b@x", Active = false }.ToUserDto();
                    return a.FullName + "|" + a.Email + "|" + a.Log + "|" + b.Email + "|" + b.Log + "|" + "12.5".ToMoney().Amount;
                }
            }
        }
        """;

    private const string HookConfig = """
        { "source": "Demo.User", "destination": "Demo.UserDto", "beforeMap": true, "afterMap": true,
          "members": { "FullName": { "custom": true }, "Email": { "condition": true }, "Log": { "ignore": true } } },
        { "source": "string", "destination": "Demo.Money", "convertUsing": true }
        """;

    [Theory]
    [InlineData(Target.Net10)]
    [InlineData(Target.NetStandard20)]
    public void Hooks_are_declared_scaffolded_and_called(Target target)
    {
        var source = target == Target.Net10 ? HookDomain : HookDomain.Replace(" = \"\";", " = \"\";");
        var run = Dump(Harness.Generate(source, Config(HookConfig), target));
        run.AssertClean(allowWarnings: true);
        var custom = run.File("Mapper.cs");
        Assert.Contains("NotImplementedException", custom);
        var modern = target == Target.Net10;
        Assert.Contains(modern ? "private static partial string MapUserDtoFullName(User source)" : "private static string MapUserDtoFullName(User source)", custom);

        // Implement the hooks like a user would.
        var implemented = modern
            ? """
              namespace Demo;
              using System;
              static partial class Mapper
              {
                  private static partial string MapUserDtoFullName(User source) => source.First + " " + source.Last;
                  private static partial bool ShouldMapUserDtoEmail(User source) => source.Active;
                  private static partial void BeforeMap(User source, UserDto destination) => destination.Log += "before;";
                  private static partial void AfterMap(User source, UserDto destination) => destination.Log += "after";
                  private static partial Money ConvertToMoney(string source) => new Money { Amount = decimal.Parse(source, System.Globalization.CultureInfo.InvariantCulture) };
              }
              """
            : """
              namespace Demo
              {
                  using System;
                  static partial class Mapper
                  {
                      private static string MapUserDtoFullName(User source) { return source.First + " " + source.Last; }
                      private static bool ShouldMapUserDtoEmail(User source) { return source.Active; }
                      static partial void BeforeMap(User source, UserDto destination) { destination.Log += "before;"; }
                      static partial void AfterMap(User source, UserDto destination) { destination.Log += "after"; }
                      private static Money ConvertToMoney(string source) { return new Money { Amount = decimal.Parse(source, System.Globalization.CultureInfo.InvariantCulture) }; }
                  }
              }
              """;
        Assert.Equal("Ada L|a@x|before;after||before;after|12.5", run.Scenario(new() { ["Mapper.cs"] = implemented }));
    }

    [Fact]
    public void Existing_customization_file_only_gets_missing_stubs()
    {
        const string existing = """
            using System;

            namespace Demo;

            static partial class Mapper
            {
                // my own helper
                private static string Helper() => "x";

                private static partial string MapUserDtoFullName(User source) => source.First;
            }
            """;
        var run = Dump(Harness.Generate(HookDomain, Config(HookConfig), existingFiles: new() { [Harness.OutputDirectory + "/Mapper.cs"] = existing }));
        var custom = run.File("Mapper.cs");
        Assert.StartsWith(existing[..existing.IndexOf("}", StringComparison.Ordinal)], custom.Replace("using Demo;\n", ""));
        Assert.Contains("// my own helper", custom);
        Assert.Contains("ShouldMapUserDtoEmail", custom);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(custom, "MapUserDtoFullName"));
        Assert.Contains(run.Result.Diagnostics, d => d.Id == DiagnosticIds.HookScaffolded);
    }

    [Fact]
    public void Update_methods_keep_collection_instances_and_nested_objects()
    {
        const string source = """
            using System.Collections.Generic;
            namespace Demo
            {
                public class Item { public string Name { get; set; } = ""; }
                public class Inner { public int Value { get; set; } }
                public class Source { public int Id { get; set; } public List<Item> Items { get; set; } = new(); public Item[]? More { get; set; } public Inner? Inner { get; set; } }
                public class ItemEntity { public string Name { get; set; } = ""; }
                public class InnerEntity { public int Value { get; set; } public string Keep { get; set; } = "keep"; }
                public class Entity
                {
                    public int Id { get; set; }
                    public List<ItemEntity> Items { get; set; } = new();
                    public ICollection<ItemEntity> More { get; } = new List<ItemEntity>();
                    public InnerEntity? Inner { get; set; }
                }
                public static class Scenario
                {
                    public static string Run()
                    {
                        var entity = new Entity { Inner = new InnerEntity { Keep = "kept" } };
                        var list = entity.Items;
                        entity.More.Add(new ItemEntity { Name = "old" });
                        new Source { Id = 5, Items = [new Item { Name = "a" }, new Item { Name = "b" }], More = [new Item { Name = "m" }], Inner = new Inner { Value = 9 } }.MapTo(entity);
                        var created = new Source { More = null }.ToEntity();
                        return $"{entity.Id} {ReferenceEquals(list, entity.Items)} {entity.Items.Count} {string.Join(",", entity.More.Select(m => m.Name))} {entity.Inner!.Value} {entity.Inner.Keep} {created.More.Count}";
                    }
                }
            }
            """;
        var run = Dump(Harness.Generate(source.Replace("namespace Demo\n", "namespace Demo\n").Replace("using System.Collections.Generic;", "using System.Collections.Generic;\nusing System.Linq;"), Config("""
            { "source": "Demo.Source", "destination": "Demo.Entity", "methods": ["create", "update"],
              "members": { "Inner": { "useDestinationValue": true } } }
            """)));
        run.AssertClean(allowWarnings: true);
        Assert.Equal("5 True 2 m 9 kept 0", run.Scenario());
    }

    [Theory]
    [InlineData(Target.Net10)]
    [InlineData(Target.NetStandard20)]
    public void Conversions_between_collections_dictionaries_and_scalars(Target target)
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Collections.ObjectModel;
            using System.Linq;
            namespace Demo
            {
                public enum Color { Red, Green }
                public class Point { public int X { get; set; } }
                public struct PointDto { public int X { get; set; } }
                public class Source
                {
                    public int[] Numbers { get; set; } = new int[0];
                    public List<int> Longs { get; set; } = new List<int>();
                    public IEnumerable<string> Set { get; set; } = new string[0];
                    public Dictionary<string, Point> Points { get; set; } = new Dictionary<string, Point>();
                    public string ColorName { get; set; } = "";
                    public Color Shade { get; set; }
                    public long Big { get; set; }
                    public string Count { get; set; } = "";
                    public Guid Id { get; set; }
                    public string Code { get; set; } = "";
                    public double? Ratio { get; set; }
                    public Point Single { get; set; }
                    public Point Maybe { get; set; }
                    public List<Point> Collected { get; set; } = new List<Point>();
                }
                public class Destination
                {
                    public List<int> Numbers { get; set; }
                    public long[] Longs { get; set; }
                    public HashSet<string> Set { get; set; }
                    public IReadOnlyDictionary<string, PointDto> Points { get; set; }
                    public Color ColorName { get; set; }
                    public string Shade { get; set; }
                    public int Big { get; set; }
                    public int Count { get; set; }
                    public string Id { get; set; }
                    public Guid Code { get; set; }
                    public decimal Ratio { get; set; }
                    public PointDto Single { get; set; }
                    public PointDto? Maybe { get; set; }
                    public ObservableCollection<PointDto> Collected { get; set; }
                }
                public static class Scenario
                {
                    public static string Run()
                    {
                        var g = Guid.NewGuid();
                        var s = new Source
                        {
                            Numbers = new[] { 1, 2 }, Longs = new List<int> { 3 }, Set = new[] { "a", "a", "b" },
                            Points = new Dictionary<string, Point> { { "p", new Point { X = 4 } } },
                            ColorName = "green", Shade = Color.Red, Big = 42, Count = "17", Id = g, Code = g.ToString(), Ratio = 0.5,
                            Single = new Point { X = 6 }, Maybe = null, Collected = new List<Point> { new Point { X = 1 } },
                        };
                        var d = s.ToDestination();
                        return string.Join("|", d.Numbers.Count, d.Longs[0], d.Set.Count, d.Points["p"].X, d.ColorName, d.Shade, d.Big, d.Count,
                            d.Id == g.ToString(), d.Code == g, d.Ratio, d.Single.X, d.Maybe.HasValue, d.Collected[0].X);
                    }
                }
            }
            """;
        var run = Dump(Harness.Generate(source, Config("""{ "source": "Demo.Source", "destination": "Demo.Destination" }"""), target, nullable: false));
        run.AssertClean();
        Assert.Equal("2|3|2|4|Green|Red|42|17|True|True|0.5|6|False|1", run.Scenario());
    }

    [Fact]
    public void Polymorphic_includes_dispatch_on_runtime_type()
    {
        const string source = """
            namespace Demo
            {
                public abstract class Animal { public string Name { get; set; } = ""; }
                public class Dog : Animal { public bool Barks { get; set; } }
                public class Cat : Animal { public int Lives { get; set; } }
                public abstract class AnimalDto { public string Name { get; set; } = ""; }
                public class DogDto : AnimalDto { public bool Barks { get; set; } }
                public class CatDto : AnimalDto { public int Lives { get; set; } }
                public static class Scenario
                {
                    public static string Run()
                    {
                        Animal[] all = [new Dog { Name = "Rex", Barks = true }, new Cat { Name = "Tom", Lives = 9 }];
                        return string.Join(",", all.Select(a => a.ToAnimalDto() switch { DogDto d => d.Name + d.Barks, CatDto c => c.Name + c.Lives, _ => "?" }));
                    }
                }
            }
            """;
        var run = Dump(Harness.Generate("using System.Linq;\n" + source, Config("""
            { "source": "Demo.Animal", "destination": "Demo.AnimalDto", "includeAllDerived": true },
            { "source": "Demo.Dog", "destination": "Demo.DogDto" },
            { "source": "Demo.Cat", "destination": "Demo.CatDto" }
            """)));
        run.AssertClean();
        Assert.Equal("RexTrue,Tom9", run.Scenario());
    }

    [Theory]
    [InlineData(Target.Net10)]
    [InlineData(Target.NetStandard20)]
    public void Cyclic_graphs_preserve_references(Target target)
    {
        const string source = """
            using System.Collections.Generic;
            namespace Demo
            {
                public class Parent { public string Name { get; set; } public List<Child> Children { get; set; } = new List<Child>(); }
                public class Child { public string Name { get; set; } public Parent Parent { get; set; } }
                public class ParentDto { public string Name { get; set; } public List<ChildDto> Children { get; set; } }
                public class ChildDto { public string Name { get; set; } public ParentDto Parent { get; set; } }
                public static class Scenario
                {
                    public static string Run()
                    {
                        var p = new Parent { Name = "P" };
                        p.Children.Add(new Child { Name = "C", Parent = p });
                        var dto = p.ToParentDto();
                        return dto.Children[0].Name + (ReferenceEquals(dto.Children[0].Parent, dto) ? " same" : " different");
                    }
                }
            }
            """;
        var run = Dump(Harness.Generate(source, Config("""{ "source": "Demo.Parent", "destination": "Demo.ParentDto" }"""), target, nullable: false));
        run.AssertClean();
        Assert.Contains(run.Result.Diagnostics, d => d.Id == DiagnosticIds.CyclicGraph);
        Assert.Equal("C same", run.Scenario());
    }

    [Fact]
    public void Projection_is_an_expression_usable_with_queryables()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Linq;
            namespace Demo
            {
                public enum Kind { A, B }
                public enum KindDto { A, B }
                public class Customer { public string Name { get; set; } = ""; }
                public class Line { public int Qty { get; set; } }
                public class Order { public int Id { get; set; } public Kind Kind { get; set; } public Customer? Customer { get; set; } public List<Line> Lines { get; set; } = []; public int? Rank { get; set; } }
                public class LineDto { public int Qty { get; set; } }
                public class CustomerDto { public string Name { get; set; } = ""; }
                public class OrderDto { public int Id { get; set; } public KindDto Kind { get; set; } public string? CustomerName { get; set; } public CustomerDto? Customer { get; set; } public List<LineDto> Lines { get; set; } = []; public int Rank { get; set; } }
                public static class Scenario
                {
                    public static string Run()
                    {
                        var orders = new[] { new Order { Id = 1, Kind = Kind.B, Customer = new Customer { Name = "Z" }, Lines = [new Line { Qty = 3 }], Rank = 4 } }.AsQueryable();
                        var dto = orders.Select(Mapper.OrderDtoProjection).Single();
                        return $"{dto.Id} {dto.Kind} {dto.CustomerName} {dto.Customer!.Name} {dto.Lines[0].Qty} {dto.Rank}";
                    }
                }
            }
            """;
        var run = Dump(Harness.Generate(source, Config("""{ "source": "Demo.Order", "destination": "Demo.OrderDto", "methods": ["projection"] }""")));
        run.AssertClean();
        Assert.Equal("1 B Z Z 3 4", run.Scenario());
    }

    [Theory]
    [InlineData(Target.Net10)]
    [InlineData(Target.NetStandard20)]
    public void Custom_members_in_projections_use_hand_written_expressions(Target target)
    {
        const string source = """
            using System.Linq;
            namespace Demo
            {
                public class Item { public string Sku { get; set; } }
                public class User { public string First { get; set; } public string Last { get; set; } public bool Vip { get; set; } public Item Item { get; set; } public decimal? Discount { get; set; } }
                public class UserDto { public string Name { get; set; } public string Tier { get; set; } public string ItemSku { get; set; } public decimal Discount { get; set; } }
                public static class Scenario
                {
                    public static string Run()
                    {
                        var users = new[] { new User { First = "Ada", Last = "L", Vip = true, Item = new Item() } }.AsQueryable();
                        var projected = users.Select(Mapper.UserDtoProjection).Single();
                        var created = users.Single().ToUserDto();
                        var tree = Mapper.UserDtoProjection.ToString();
                        return projected.Name + "|" + projected.Tier + "|" + projected.ItemSku + "|" + projected.Discount + "|"
                            + created.Name + "|" + created.Tier + "|" + created.ItemSku + "|" + created.Discount + "|" + (tree.Contains("Inline") ? "inline left" : "plain");
                    }
                }
            }
            """;
        var run = Dump(Harness.Generate(source, Config("""
            {
              "source": "Demo.User", "destination": "Demo.UserDto", "methods": ["create", "projection"],
              "members": {
                "Name": { "custom": true },
                "Tier": { "custom": true },
                "ItemSku": { "nullSubstitute": "\"none\"" },
                "Discount": { "nullSubstitute": "-1m" }
              }
            }
            """), target, nullable: false));
        run.AssertClean(allowWarnings: true);
        Assert.Contains("ExpandInlined<User, UserDto>(source =>", run.File("Mapper.g.cs"));
        var custom = run.File("Mapper.cs");
        Assert.Contains("Expression<Func<User, string>> ProjectUserDtoName()", custom);

        // Implement the hooks like a user would; the projection splices the expressions into one plain tree.
        var modern = target == Target.Net10;
        var implemented = modern
            ? """
              namespace Demo;
              using System;
              using System.Linq.Expressions;
              static partial class Mapper
              {
                  private static partial string MapUserDtoName(User source) => source.First + " " + source.Last;
                  private static partial Expression<Func<User, string>> ProjectUserDtoName() => source => source.First + " " + source.Last;
                  private static partial string MapUserDtoTier(User source) => source.Vip ? "Gold" : "Std";
                  private static partial Expression<Func<User, string>> ProjectUserDtoTier() => source => source.Vip ? "Gold" : "Std";
              }
              """
            : """
              namespace Demo
              {
                  using System;
                  using System.Linq.Expressions;
                  static partial class Mapper
                  {
                      private static string MapUserDtoName(User source) { return source.First + " " + source.Last; }
                      private static Expression<Func<User, string>> ProjectUserDtoName() { return source => source.First + " " + source.Last; }
                      private static string MapUserDtoTier(User source) { return source.Vip ? "Gold" : "Std"; }
                      private static Expression<Func<User, string>> ProjectUserDtoTier() { return source => source.Vip ? "Gold" : "Std"; }
                  }
              }
              """;
        Assert.Equal("Ada L|Gold|none|-1|Ada L|Gold|none|-1|plain", run.Scenario(new() { ["Mapper.cs"] = implemented }));
    }

    [Fact]
    public void Reverse_maps_unflatten_and_member_paths_assign_nested_members()
    {
        const string source = """
            namespace Demo
            {
                public class Customer { public string Name { get; set; } = ""; public string Email { get; set; } = ""; }
                public class Order { public int Id { get; set; } public Customer? Customer { get; set; } }
                public class OrderDto { public int Id { get; set; } public string CustomerName { get; set; } = ""; public string CustomerEmail { get; set; } = ""; public string Label { get; set; } = ""; }
                public static class Scenario
                {
                    public static string Run()
                    {
                        var order = new OrderDto { Id = 2, CustomerName = "Ann", CustomerEmail = "ann@x", Label = "L" }.ToOrder();
                        var back = order.ToOrderDto();
                        return $"{order.Id} {order.Customer!.Name} {order.Customer.Email} {back.CustomerName}";
                    }
                }
            }
            """;
        var run = Dump(Harness.Generate(source, Config("""
            { "source": "Demo.Order", "destination": "Demo.OrderDto", "reverse": true, "members": { "Label": { "ignore": true } } }
            """)));
        run.AssertClean();
        Assert.Equal("2 Ann ann@x Ann", run.Scenario());
    }

    [Fact]
    public void Ambiguous_type_names_are_qualified()
    {
        const string source = """
            namespace Demo.A { public class Item { public int Id { get; set; } } public class Thing { } }
            namespace Demo.B { public class Item { public int Id { get; set; } } public class Thing { } }
            namespace Demo.C { public class Box { public Demo.A.Item? Item { get; set; } } public class BoxDto { public Demo.B.Item? Item { get; set; } } }
            """;
        var run = Dump(Harness.Generate(source, Config("""{ "source": "Demo.C.Box", "destination": "Demo.C.BoxDto" }""")));
        run.AssertClean();
        Assert.Contains("global::Demo.B.Item", run.File("Mapper.g.cs"));
    }

    [Fact]
    public void Unmapped_and_invalid_configuration_is_reported()
    {
        const string source = """
            namespace Demo
            {
                public class S { public int A { get; set; } }
                public class D { public int A { get; set; } public int Missing { get; set; } }
            }
            """;
        var run = Dump(Harness.Generate(source, Config("""
            { "source": "Demo.S", "destination": "Demo.D", "members": { "Nope": { "ignore": true }, "A": { "from": "B" } } },
            { "source": "Demo.Unknown", "destination": "Demo.D" }
            """)));
        Assert.Contains(run.Result.Diagnostics, d => d.Id == DiagnosticIds.UnknownMember && d.Member == "Nope");
        Assert.Contains(run.Result.Diagnostics, d => d.Id == DiagnosticIds.PathNotFound && d.Member == "A");
        Assert.Contains(run.Result.Diagnostics, d => d.Id == DiagnosticIds.TypeNotFound);
        Assert.Contains(run.Result.Diagnostics, d => d.Id == DiagnosticIds.UnmappedMember && d.Member == "Missing" && d.Severity == Severity.Warning);
        Assert.Contains("// Not mapped (no matching source member): Missing", run.File("Mapper.g.cs"));
    }

    [Fact]
    public void Multi_target_projects_get_code_valid_for_every_target()
    {
        // netstandard2.0 with C# 8 and nullable annotations, plus net10.0 with C# 14.
        var modern = Harness.CreateCompilation(BasicMappingTests.OrderDomain, Target.Net10);
        var run = Dump(Harness.Generate(BasicMappingTests.OrderDomain, BasicMappingTests.OrderConfig, Target.NetStandard20,
            Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp8, additionalTargets: [modern]));
        run.AssertClean();
        var code = run.File("OrderMapper.g.cs");
        Assert.DoesNotContain("ThrowIfNull", code);
        Assert.DoesNotContain("[..", code);
        Assert.DoesNotContain("namespace Demo.Mapping;", code);
    }
}

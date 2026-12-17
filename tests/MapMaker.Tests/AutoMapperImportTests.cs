using MapMaker.Configuration;
using MapMaker.Engine;
using MapMaker.Import;
using Microsoft.CodeAnalysis.CSharp;

namespace MapMaker.Tests;

public class AutoMapperImportTests(ITestOutputHelper output)
{
    private const string Domain = """
        using System;
        using System.Collections.Generic;
        using System.Linq;

        namespace Shop.Domain
        {
            public class Customer { public int Id { get; set; } public string First { get; set; } = ""; public string Last { get; set; } = ""; public string? Email { get; set; } public Address? Address { get; set; } }
            public class Address { public string City { get; set; } = ""; }
            public class Order
            {
                public int Id { get; set; }
                public Customer Customer { get; set; } = new();
                public List<OrderLine> Lines { get; set; } = new();
                public string Notes { get; set; } = "";
                public bool IsRush { get; set; }
            }
            public class OrderLine { public string Sku { get; set; } = ""; public int Qty { get; set; } public decimal Price { get; set; } }
            public static class Formatting { public const string Unknown = "(unknown)"; }
        }

        namespace Shop.Contracts
        {
            public class CustomerDto { public int Id { get; set; } public string FullName { get; set; } = ""; public string Email { get; set; } = ""; public string City { get; set; } = ""; }
            public class OrderDto
            {
                public int Id { get; set; }
                public string Buyer { get; set; } = "";
                public CustomerDto? Customer { get; set; }
                public List<OrderLineDto> Lines { get; set; } = new();
                public decimal Total { get; set; }
                public string Priority { get; set; } = "";
                public string? Notes { get; set; }
                public string Audit { get; set; } = "";
                public int LineCount { get; set; }
            }
            public class OrderLineDto { public string Sku { get; set; } = ""; public int Quantity { get; set; } public decimal Price { get; set; } }
        }

        namespace Shop.Mapping
        {
            using System.Collections.Generic;
            using System.Linq;
            using AutoMapper;
            using AutoMapper.QueryableExtensions;
            using Shop.Domain;
            using Shop.Contracts;

            public class OrderProfile : Profile
            {
                public OrderProfile()
                {
                    CreateMap<Customer, CustomerDto>()
                        .ForMember(d => d.FullName, o => o.MapFrom(s => s.First + " " + s.Last))
                        .ForMember(d => d.Email, o => o.NullSubstitute(Formatting.Unknown))
                        .ForMember(d => d.City, o => o.MapFrom(s => s.Address.City));

                    CreateMap<OrderLine, OrderLineDto>()
                        .ForMember(d => d.Quantity, o => o.MapFrom(s => s.Qty))
                        .ReverseMap();

                    CreateMap<Order, OrderDto>()
                        .ForMember(d => d.Buyer, o => o.MapFrom(s => s.Customer.Last))
                        .ForMember(d => d.Total, o => o.MapFrom(s => s.Lines.Sum(l => l.Qty * l.Price)))
                        .ForMember(d => d.Priority, opt =>
                        {
                            opt.Condition(s => s.IsRush);
                            opt.MapFrom(s => "RUSH");
                        })
                        .ForMember(d => d.Notes, o => o.Ignore())
                        .ForMember(d => d.LineCount, o => o.MapFrom((s, d, m, ctx) => ctx.Mapper.Map<List<OrderLineDto>>(s.Lines).Count))
                        .AfterMap((s, d) =>
                        {
                            d.Audit = "mapped " + s.Id;
                        })
                        .AddTransform<string>(x => x.Trim());
                }
            }

            public class OrderService
            {
                private readonly IMapper _mapper;
                public OrderService(IMapper mapper) { _mapper = mapper; }
                public OrderDto Get(Order order) => _mapper.Map<OrderDto>(order);
                public void Update(OrderLineDto dto, OrderLine line) => _mapper.Map(dto, line);
                public List<CustomerDto> All(List<Customer> customers) => _mapper.Map<List<CustomerDto>>(customers);
                public List<CustomerDto> Query(IQueryable<Customer> customers) => customers.ProjectTo<CustomerDto>(_mapper.ConfigurationProvider).ToList();
            }
        }

        namespace Demo
        {
            using Shop.Domain;
            using Shop.Mapping;

            public static class Scenario
            {
                public static string Run()
                {
                    var order = new Order
                    {
                        Id = 4, IsRush = true,
                        Customer = new Customer { First = "Ada", Last = "Lovelace" },
                        Lines = new List<OrderLine> { new OrderLine { Sku = "A", Qty = 2, Price = 3m } },
                        Notes = "n",
                    };
                    var dto = order.ToOrderDto();
                    var line = new Shop.Contracts.OrderLineDto { Sku = "B", Quantity = 5 }.ToOrderLine();
                    var customers = new List<Customer> { order.Customer }.ToCustomerDtoList();
                    var projected = new List<Customer> { new Customer { First = "Grace", Last = "Hopper", Address = new Address { City = "NYC" } } }
                        .AsQueryable().Select(OrderMapper.CustomerDtoProjection).Single();
                    return string.Join("|", projected.FullName, projected.Email, projected.City, dto.Buyer, dto.Total, dto.Priority, dto.Notes ?? "null", dto.Audit, dto.Customer!.FullName,
                        dto.Customer.Email, dto.Customer.City, line.Qty, customers.Count, dto.LineCount);
                }
            }
        }
        """;

    [Fact]
    public void Imports_profile_into_configuration_and_hand_written_hooks()
    {
        var compilation = Harness.CreateCompilation(Domain, extraFiles: [("/project/AutoMapper.cs", AutoMapperStub.Source)]);
        var import = new AutoMapperImporter(compilation, new AutoMapperImportOptions { BaseDirectory = "/project" }).Import();
        var json = ConfigSerializer.Serialize(import.Config);
        output.WriteLine(json);
        foreach (var d in import.Diagnostics) output.WriteLine(d.ToString());
        foreach (var c in import.CallSites) output.WriteLine($"{c.Location}: {c.Original}  =>  {c.Replacement}");

        Assert.Equal(1, import.ProfileCount);
        Assert.Equal(4, import.MapCount);
        Assert.Contains("\"from\": \"Customer.Last\"", json);
        Assert.Contains("\"from\": \"Qty\"", json);
        Assert.Contains(import.Diagnostics, d => d.Message.Contains("AddTransform", StringComparison.Ordinal));
        Assert.Contains(import.CallSites, c => c.Replacement == "order.ToOrderDto()");
        Assert.Contains(import.CallSites, c => c.Replacement == "dto.MapTo(line)");
        Assert.Contains(import.CallSites, c => c.Replacement == "customers.ToCustomerDtoList()");

        var config = ConfigSerializer.Deserialize(json);
        var result = MapMakerEngine.Generate(new GenerationRequest
        {
            Config = config,
            OutputDirectory = Harness.OutputDirectory,
            Compilations = [compilation],
            ReadFile = _ => null,
            HookImplementations = import.Hooks,
            ClassArtifacts = import.Artifacts,
        });
        var run = new Run(compilation, result);
        output.WriteLine(run.AllGenerated);
        foreach (var d in result.Diagnostics) output.WriteLine(d.ToString());
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Severity.Error);

        var custom = run.File("OrderMapper.cs");
        Assert.Contains("source.First + \" \" + source.Last", custom);
        Assert.Contains("destination.Audit = \"mapped \" + source.Id;", custom);
        Assert.Contains("TODO(MapMaker)", custom);
        Assert.Contains("AddTransform", custom);
        Assert.Contains("ProjectCustomerDtoFullName()", custom);
        Assert.Contains("source => source.First + \" \" + source.Last", custom);
        Assert.Contains(import.CallSites, c => c.Replacement == "customers.Select(OrderMapper.CustomerDtoProjection)");

        Assert.Equal("Grace Hopper|(unknown)|NYC|Lovelace|6|RUSH|null|mapped 4|Ada Lovelace|(unknown)||5|1|1", run.Scenario());
    }
}

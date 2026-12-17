namespace MapMaker.Tests;

public class BasicMappingTests(ITestOutputHelper output)
{
    internal const string OrderDomain = """
        using System;
        using System.Collections.Generic;

        namespace Demo.Domain
        {
            public enum OrderStatus { Pending, Shipped, Cancelled }

            public class Customer
            {
                public int Id { get; set; }
                public string Name { get; set; } = "";
                public Address? Address { get; set; }
            }

            public class Address
            {
                public string Street { get; set; } = "";
                public string City { get; set; } = "";
            }

            public class OrderLine
            {
                public string Product { get; set; } = "";
                public int Quantity { get; set; }
                public decimal Price { get; set; }
            }

            public class Order
            {
                public int Id { get; set; }
                public DateTime Placed { get; set; }
                public OrderStatus Status { get; set; }
                public Customer? Customer { get; set; }
                public List<OrderLine> Lines { get; set; } = new List<OrderLine>();
                public int? Priority { get; set; }
                public decimal GetTotal() { decimal t = 0; foreach (var l in Lines) t += l.Price * l.Quantity; return t; }
                public string Internal { get; set; } = "";
            }
        }

        namespace Demo.Contracts
        {
            public enum OrderStatusDto { Pending, Shipped, Cancelled }

            public class AddressDto
            {
                public string Street { get; set; } = "";
                public string City { get; set; } = "";
            }

            public class CustomerDto
            {
                public int Id { get; set; }
                public string Name { get; set; } = "";
                public AddressDto? Address { get; set; }
            }

            public class OrderLineDto
            {
                public string Product { get; set; } = "";
                public int Quantity { get; set; }
                public decimal Price { get; set; }
            }

            public class OrderDto
            {
                public int Id { get; set; }
                public DateTime Placed { get; set; }
                public OrderStatusDto Status { get; set; }
                public string? CustomerName { get; set; }
                public string? CustomerAddressCity { get; set; }
                public CustomerDto? Customer { get; set; }
                public IReadOnlyList<OrderLineDto> Lines { get; set; } = new List<OrderLineDto>();
                public int Priority { get; set; }
                public decimal Total { get; set; }
                public int LinesCount { get; set; }
            }
        }

        namespace Demo
        {
            using Demo.Domain;
            using Demo.Contracts;
            using Demo.Mapping;

            public static class Scenario
            {
                public static string Run()
                {
                    var order = new Order
                    {
                        Id = 7,
                        Status = OrderStatus.Shipped,
                        Customer = new Customer { Id = 3, Name = "Ada", Address = new Address { City = "London", Street = "Main" } },
                        Lines = new List<OrderLine> { new OrderLine { Product = "Pen", Quantity = 2, Price = 1.5m } },
                        Internal = "secret",
                    };
                    var dto = order.ToOrderDto();
                    var empty = new Order { Id = 8 }.ToOrderDto();
                    return string.Join("|", dto.Id, dto.Status, dto.CustomerName, dto.CustomerAddressCity, dto.Customer.Address.City,
                        dto.Lines.Count, dto.Lines[0].Product, dto.Priority, dto.Total, dto.LinesCount,
                        empty.CustomerName ?? "null", empty.Customer == null ? "null" : "x");
                }
            }
        }
        """;

    internal const string OrderConfig = """
        {
          "namespace": "Demo.Mapping",
          "mappers": [
            {
              "class": "OrderMapper",
              "maps": [
                { "source": "Demo.Domain.Order", "destination": "Demo.Contracts.OrderDto",
                  "members": { } }
              ]
            }
          ]
        }
        """;

    /// <summary>Removes nullable reference annotations for C# 7.3 sources.</summary>
    internal static string StripNullable(string source) =>
        System.Text.RegularExpressions.Regex.Replace(source, @"(?<=[\w>\]])(?<!\bint)\?(?=[ \),>])", "");

    [Theory]
    [InlineData(Target.Net10, null)]
    [InlineData(Target.NetStandard20, null)]
    [InlineData(Target.Net472, null)]
    public void Maps_order_graph(Target target, string? _)
    {
        var source = target == Target.Net10 ? OrderDomain : StripNullable(OrderDomain);
        var run = Harness.Generate(source, OrderConfig, target);
        output.WriteLine(run.AllGenerated);
        foreach (var d in run.Result.Diagnostics) output.WriteLine(d.ToString());
        run.AssertClean();
        if (target == Target.Net472) return; // compile only (cannot load .NET Framework assemblies here)
        Assert.Equal("7|Shipped|Ada|London|London|1|Pen|0|3.0|1|null|null", run.Scenario());
    }
}

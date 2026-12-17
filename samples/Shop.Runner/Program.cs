using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AutoMapper;
using Shop.Contracts;
using Shop.Domain;
using Shop.Profiles;

namespace Shop.Runner
{
    public static class Program
    {
        public static int Main()
        {
            var mapper = new MapperConfiguration(c => c.AddProfile<ShopProfile>()).CreateMapper();
            var failures = 0;

            void Compare<T>(string name, T automapper, T generated)
            {
                var expected = JsonSerializer.Serialize(automapper);
                var actual = JsonSerializer.Serialize(generated);
                if (expected == actual)
                {
                    Console.WriteLine($"same      {name}");
                    return;
                }
                failures++;
                Console.WriteLine($"DIFFERENT {name}");
                Console.WriteLine($"  AutoMapper: {expected}");
                Console.WriteLine($"  generated:  {actual}");
            }

            var customer = new Customer
            {
                Id = 7,
                FirstName = "Ada",
                LastName = "Lovelace",
                Email = "ada@example.com",
                IsVip = true,
                Address = new Address { Street = "1 Analytical Way", City = "London", PostalCode = "N1", Country = "UK" },
            };
            var pen = new Product { Id = 1, Sku = "PEN", Name = "Pen", Price = 2.5m };
            var order = new Order
            {
                Id = 42,
                Number = "SO-42",
                Customer = customer,
                Status = OrderStatus.Shipped,
                ShippingAddress = customer.Address,
                ShippedUtc = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc),
                Lines =
                {
                    new OrderLine { Product = pen, Quantity = 3, UnitPrice = 2.5m, Discount = 1m },
                    new OrderLine { Product = null, Quantity = 1, UnitPrice = 10m },
                },
            };
            customer.Orders.Add(order);
            var draft = new Order { Id = 43, Number = "SO-43", Customer = new Customer { FirstName = "Grace", LastName = "Hopper" } };

            Compare("Order -> OrderDto", mapper.Map<OrderDto>(order), order.ToOrderDto());
            Compare("Order (sparse) -> OrderDto", mapper.Map<OrderDto>(draft), draft.ToOrderDto());
            Compare("Order -> OrderListItem list", mapper.Map<List<OrderListItem>>(new[] { order, draft }), new[] { order, draft }.ToOrderListItemList());
            Compare("Address <-> AddressDto", mapper.Map<Address>(mapper.Map<AddressDto>(customer.Address)), customer.Address.ToAddressDto().ToAddress());

            var customers = new[] { customer, new Customer { Id = 8, FirstName = "Alan", LastName = "Turing", Address = new Address { City = "Wilmslow" } } }.AsQueryable();
            Compare("ProjectTo CustomerSummaryDto",
                AutoMapper.QueryableExtensions.Extensions.ProjectTo<CustomerSummaryDto>(customers, mapper.ConfigurationProvider).ToList(),
                customers.Select(ShopMapper.CustomerSummaryDtoProjection).ToList());
            // The projection must be a plain expression tree that query providers can translate.
            var projectionText = ShopMapper.CustomerSummaryDtoProjection.ToString();
            Console.WriteLine("projection: " + projectionText);
            if (projectionText.Contains("Inline") || projectionText.Contains("Project")) failures++;

            Compare("Customer -> CustomerSummaryDto", mapper.Map<CustomerSummaryDto>(customer), customer.ToCustomerSummaryDto());

            Payment[] payments = { new CardPayment { Amount = 5, Last4 = "4242" }, new BankTransfer { Amount = 6, Iban = "DE89370400440532013000" } };
            foreach (var payment in payments)
            {
                Compare($"{payment.GetType().Name} -> PaymentDto (as {mapper.Map<PaymentDto>(payment).GetType().Name})",
                    (object)mapper.Map<PaymentDto>(payment), payment.ToPaymentDto());
            }

            foreach (var email in new[] { "new@example.com", "  " })
            {
                var request = new EditCustomerRequest { FirstName = "Ada", LastName = "King", Email = email, Address = new AddressDto { City = "Ockham" } };
                Customer a = Clone(customer), b = Clone(customer);
                mapper.Map(request, a);
                request.MapTo(b);
                Compare($"EditCustomerRequest -> existing Customer (email '{email}')", Snapshot(a), Snapshot(b));
            }

            Console.WriteLine(failures == 0 ? "All results match." : $"{failures} difference(s).");
            return failures == 0 ? 0 : 1;
        }

        private static Customer Clone(Customer c) => new Customer
        {
            Id = c.Id, FirstName = c.FirstName, LastName = c.LastName, Email = c.Email, IsVip = c.IsVip, Address = c.Address,
        };

        private static object Snapshot(Customer c) => new { c.Id, c.FirstName, c.LastName, c.Email, c.IsVip, c.Address, Orders = c.Orders.Count };
    }
}

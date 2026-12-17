using System;
using System.Collections.Generic;

namespace Shop.Domain
{
    public enum OrderStatus
    {
        Draft,
        Placed,
        Shipped,
        Cancelled,
    }

    public abstract class Entity
    {
        public int Id { get; set; }
        public DateTime CreatedUtc { get; set; }
    }

    public class Address
    {
        public string Street { get; set; }
        public string City { get; set; }
        public string PostalCode { get; set; }
        public string Country { get; set; }
    }

    public class Customer : Entity
    {
        public string FirstName { get; set; }
        public string LastName { get; set; }
        public string Email { get; set; }
        public Address Address { get; set; }
        public bool IsVip { get; set; }
        public List<Order> Orders { get; set; } = new List<Order>();

        public string GetFullName() => FirstName + " " + LastName;
    }

    public class Product : Entity
    {
        public string Sku { get; set; }
        public string Name { get; set; }
        public decimal Price { get; set; }
    }

    public class OrderLine
    {
        public Product Product { get; set; }
        public int Quantity { get; set; }
        public decimal UnitPrice { get; set; }
        public decimal? Discount { get; set; }
    }

    public class Order : Entity
    {
        public string Number { get; set; }
        public Customer Customer { get; set; }
        public OrderStatus Status { get; set; }
        public Address ShippingAddress { get; set; }
        public List<OrderLine> Lines { get; set; } = new List<OrderLine>();
        public DateTime? ShippedUtc { get; set; }
        public string InternalNotes { get; set; }

        public decimal Total()
        {
            decimal total = 0;
            foreach (var line in Lines) total += line.Quantity * line.UnitPrice - (line.Discount ?? 0);
            return total;
        }
    }

    public abstract class Payment
    {
        public decimal Amount { get; set; }
    }

    public class CardPayment : Payment
    {
        public string Last4 { get; set; }
    }

    public class BankTransfer : Payment
    {
        public string Iban { get; set; }
    }
}

using System;
using System.Collections.Generic;

namespace Shop.Contracts
{
    public enum OrderState
    {
        Draft,
        Placed,
        Shipped,
        Cancelled,
    }

    public class AddressDto
    {
        public string Street { get; set; }
        public string City { get; set; }
        public string PostalCode { get; set; }
        public string Country { get; set; }
    }

    public class CustomerSummaryDto
    {
        public int Id { get; set; }
        public string FullName { get; set; }
        public string Email { get; set; }
        public string AddressCity { get; set; }
        public string Tier { get; set; }
    }

    public class OrderLineDto
    {
        public string ProductSku { get; set; }
        public string ProductName { get; set; }
        public int Quantity { get; set; }
        public decimal UnitPrice { get; set; }
        public decimal Discount { get; set; }
        public decimal LineTotal { get; set; }
    }

    public class OrderDto
    {
        public int Id { get; set; }
        public string Number { get; set; }
        public OrderState Status { get; set; }
        public string CustomerFullName { get; set; }
        public string CustomerEmail { get; set; }
        public AddressDto ShippingAddress { get; set; }
        public List<OrderLineDto> Lines { get; set; }
        public decimal Total { get; set; }
        public DateTime? ShippedUtc { get; set; }
        public string DisplayName { get; set; }
    }

    /// <summary>Immutable read model built through its constructor.</summary>
    public class OrderListItem
    {
        public OrderListItem(int id, string number, string customerFullName)
        {
            Id = id;
            Number = number;
            CustomerFullName = customerFullName;
        }

        public int Id { get; }
        public string Number { get; }
        public string CustomerFullName { get; }
        public int LineCount { get; set; }
    }

    public class EditCustomerRequest
    {
        public string FirstName { get; set; }
        public string LastName { get; set; }
        public string Email { get; set; }
        public AddressDto Address { get; set; }
    }

    public abstract class PaymentDto
    {
        public decimal Amount { get; set; }
    }

    public class CardPaymentDto : PaymentDto
    {
        public string Last4 { get; set; }
    }

    public class BankTransferDto : PaymentDto
    {
        public string Iban { get; set; }
    }
}

using System.Linq;
using AutoMapper;
using Shop.Contracts;
using Shop.Domain;

namespace Shop.Profiles
{
    public class ShopProfile : Profile
    {
        public ShopProfile()
        {
            CreateMap<Address, AddressDto>().ReverseMap();

            CreateMap<Customer, CustomerSummaryDto>()
                .ForMember(d => d.Tier, o => o.MapFrom(s => s.IsVip ? "Gold" : "Standard"));

            CreateMap<OrderLine, OrderLineDto>()
                .ForMember(d => d.Discount, o => o.NullSubstitute(0m))
                .ForMember(d => d.LineTotal, o => o.MapFrom(s => s.Quantity * s.UnitPrice - (s.Discount ?? 0)));

            CreateMap<Order, OrderDto>()
                .ForMember(d => d.Status, o => o.MapFrom(s => s.Status))
                .ForMember(d => d.DisplayName, o => o.Ignore())
                .AfterMap((s, d) => d.DisplayName = s.Number + " (" + s.Customer.LastName + ")");

            CreateMap<Order, OrderListItem>()
                .ForMember(d => d.LineCount, o => o.MapFrom(s => s.Lines.Count));

            CreateMap<EditCustomerRequest, Customer>()
                .ForMember(d => d.Id, o => o.Ignore())
                .ForMember(d => d.CreatedUtc, o => o.Ignore())
                .ForMember(d => d.IsVip, o => o.Ignore())
                .ForMember(d => d.Orders, o => o.Ignore())
                .ForMember(d => d.Email, o => o.Condition(s => !string.IsNullOrWhiteSpace(s.Email)));

            CreateMap<Payment, PaymentDto>()
                .Include<CardPayment, CardPaymentDto>()
                .Include<BankTransfer, BankTransferDto>();
            CreateMap<CardPayment, CardPaymentDto>();
            CreateMap<BankTransfer, BankTransferDto>()
                .ForMember(d => d.Iban, o => o.MapFrom(s => "****" + s.Iban.Substring(s.Iban.Length - 4)));
        }
    }
}

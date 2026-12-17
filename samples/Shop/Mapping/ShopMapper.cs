// Hand-written part of ShopMapper. MapMaker created this file once; it only ever appends
// stubs for newly configured hooks to it. The generated part is in ShopMapper.g.cs.

using System;
using System.Linq;
using System.Linq.Expressions;
using Shop.Contracts;
using Shop.Domain;

namespace Shop.Profiles
{
    static partial class ShopMapper
    {
        // Imported from AutoMapper (Profiles/ShopProfile.cs:15):
        //   .ForMember(d => d.Tier, o => o.MapFrom(s => s.IsVip ? "Gold" : "Standard"))
        /// <summary>Produces the value of CustomerSummaryDto.Tier.</summary>
        private static string MapCustomerSummaryDtoTier(Customer source) =>
            source.IsVip ? "Gold" : "Standard";

        // Imported from AutoMapper (Profiles/ShopProfile.cs:15):
        //   .ForMember(d => d.Tier, o => o.MapFrom(s => s.IsVip ? "Gold" : "Standard"))
        // Used in projections: the query provider translates this expression (no method calls it cannot translate).
        /// <summary>Expression producing CustomerSummaryDto.Tier in projections; it must be translatable by the query provider.</summary>
        private static Expression<Func<Customer, string>> ProjectCustomerSummaryDtoTier() =>
            source => source.IsVip ? "Gold" : "Standard";

        // Imported from AutoMapper (Profiles/ShopProfile.cs:19):
        //   .ForMember(d => d.LineTotal, o => o.MapFrom(s => s.Quantity * s.UnitPrice - (s.Discount ?? 0)))
        /// <summary>Produces the value of OrderLineDto.LineTotal.</summary>
        private static decimal MapOrderLineDtoLineTotal(OrderLine source) =>
            source.Quantity * source.UnitPrice - (source.Discount ?? 0);

        // Imported from AutoMapper AfterMap actions.
        /// <summary>Runs after all members are copied.</summary>
        static partial void AfterMap(Order source, OrderDto destination)
        {
            // From AutoMapper AfterMap at Profiles/ShopProfile.cs:24
            destination.DisplayName = source.Number + " (" + source.Customer.LastName + ")";
        }

        // Imported from AutoMapper (Profiles/ShopProfile.cs:34):
        //   .ForMember(d => d.Email, o => o.Condition(s => !string.IsNullOrWhiteSpace(s.Email)))
        /// <summary>Decides whether Customer.Email is assigned.</summary>
        private static bool ShouldMapCustomerEmail(EditCustomerRequest source) =>
            !string.IsNullOrWhiteSpace(source.Email);

        // Imported from AutoMapper (Profiles/ShopProfile.cs:41):
        //   .ForMember(d => d.Iban, o => o.MapFrom(s => "****" + s.Iban.Substring(s.Iban.Length - 4)))
        // Review: AutoMapper evaluated MapFrom expressions null-safely; this code throws if an intermediate value is null.
        /// <summary>Produces the value of BankTransferDto.Iban.</summary>
        private static string MapBankTransferDtoIban(BankTransfer source) =>
            "****" + source.Iban.Substring(source.Iban.Length - 4);
    }
}

# AutoMapper migration notes

Imported 10 map(s) from 1 profile(s).

1. Review the generated `*.g.cs` files and the hand-written `*.cs` files next to them.
   Search the hand-written files for `TODO` and `REVIEW`: these mark behavior that was configured
   in AutoMapper and could not be translated automatically.
2. Replace the call sites below.
3. Delete the AutoMapper profiles, the `IMapper` registrations and the package reference.
4. Run `mapmaker generate` whenever the types change (`mapmaker check` in CI).

## Call sites

| Location | AutoMapper | Replacement |
|---|---|---|
| Services/OrderService.cs:20 | `_mapper.Map<OrderDto>(order)` | `order.ToOrderDto()` |
| Services/OrderService.cs:22 | `_mapper.Map<List<OrderListItem>>(orders)` | `orders.ToOrderListItemList()` |
| Services/OrderService.cs:25 | `customers.ProjectTo<CustomerSummaryDto>(_mapper.ConfigurationProvider)` | `customers.Select(ShopMapper.CustomerSummaryDtoProjection)` |
| Services/OrderService.cs:27 | `_mapper.Map(request, customer)` | `request.MapTo(customer)` |
| Services/OrderService.cs:29 | `_mapper.Map<PaymentDto>(payment)` | `payment.ToPaymentDto()` |
| Services/OrderService.cs:31 | `_mapper.Map<Address>(dto)` | `dto.ToAddress()` |


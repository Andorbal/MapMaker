using System.Collections.Generic;
using System.Linq;
using AutoMapper;
using AutoMapper.QueryableExtensions;
using Shop.Contracts;
using Shop.Domain;

namespace Shop.Services
{
    /// <summary>Typical AutoMapper call sites; the importer lists their replacements.</summary>
    public class OrderService
    {
        private readonly IMapper _mapper;

        public OrderService(IMapper mapper)
        {
            _mapper = mapper;
        }

        public OrderDto Get(Order order) => _mapper.Map<OrderDto>(order);

        public List<OrderListItem> List(IEnumerable<Order> orders) => _mapper.Map<List<OrderListItem>>(orders);

        public List<CustomerSummaryDto> Customers(IQueryable<Customer> customers) =>
            customers.ProjectTo<CustomerSummaryDto>(_mapper.ConfigurationProvider).ToList();

        public void Edit(EditCustomerRequest request, Customer customer) => _mapper.Map(request, customer);

        public PaymentDto Payment(Payment payment) => _mapper.Map<PaymentDto>(payment);

        public Address ToAddress(AddressDto dto) => _mapper.Map<Address>(dto);
    }
}

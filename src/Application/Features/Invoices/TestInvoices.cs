using Elysian.Application.Features.Payments;
using Elysian.Domain.Security;
using MediatR;

namespace Elysian.Application.Features.Invoices
{
    /// <summary>
    /// Removes every test invoice the site holds, sent and paid ones too: none of them was ever owed.
    /// Real invoices are never touched.
    /// </summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record RemoveTestInvoicesCommand : IRequest<RemovedTestsModel>;

    public class RemoveTestInvoicesCommandHandler(TestCleanup cleanup) : IRequestHandler<RemoveTestInvoicesCommand, RemovedTestsModel>
    {
        public async Task<RemovedTestsModel> Handle(RemoveTestInvoicesCommand request, CancellationToken cancellationToken) =>
            new(0, 0, await cleanup.RemoveInvoicesAsync(cancellationToken));
    }
}

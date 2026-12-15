using Erp.Kernel.Contracts.Documents;

namespace Erp.Hrm.Infrastructure.Employments.IdCards;

/// <summary>
/// The card the ID card service is printing right now (slice S1.73a, FR-HRM-EMP-14): the card's PDF is made before its row is written (so a card that could not be printed
/// leaves nothing behind), so the template data provider and the file owner answer for this one id from what the service prepared, for the request that is issuing it. Scoped
/// to the request; never set from request input.
/// </summary>
internal sealed class IdCardIssuing
{
    public Guid? Id { get; private set; }

    public Guid CompanyId { get; private set; }

    public TemplateData? Data { get; private set; }

    public bool Allows(Guid id) => Id == id;

    public IDisposable Begin(Guid id, Guid companyId, TemplateData data)
    {
        Id = id;
        CompanyId = companyId;
        Data = data;
        return new Scope(this);
    }

    private sealed class Scope(IdCardIssuing owner) : IDisposable
    {
        public void Dispose()
        {
            owner.Id = null;
            owner.Data = null;
        }
    }
}

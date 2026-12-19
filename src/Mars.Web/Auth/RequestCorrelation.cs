namespace Mars.Web.Auth;

public sealed class RequestCorrelation
{
    public Guid Id { get; } = Guid.NewGuid();
}

namespace Upton.Pdm.Domain;

public static class CycleTimeSchemeRoutes
{
    public const string Collection = "/api/design-tools/cycle-time/schemes";
    public const string Detail = Collection + "/{id:guid}";
    public const string Batch = Collection + "/batch";
}

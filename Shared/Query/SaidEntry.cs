namespace Orisumi.Query;

public sealed record SaidEntry(long At, string? Device, string? DeviceName, string Source, string Session,
    string? Title, string? Cwd, string Role, string? Via, string Text, string Ref, IReadOnlyList<Observer> ObservedBy)
{
    public void Write(JsonOutput output, QueryRange range) => output.WriteObject(json =>
    {
        json.WriteString("at", range.Format(At));
        json.WriteString("device", Device);
        json.WriteString("device_name", DeviceName);
        json.WriteString("source", Source);
        json.WriteString("session", Session);
        json.WriteString("title", Title);
        json.WriteString("cwd", Cwd);
        json.WriteString("role", Role);
        json.WriteString("via", Via);
        json.WriteString("text", Text);
        json.WriteString("ref", Ref);
        Observer.Write(json, ObservedBy);
    });
}

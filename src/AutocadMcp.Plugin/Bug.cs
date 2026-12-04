namespace AutocadMcp.Plugin;

internal static class Bug
{
    internal static string Text(object value) => Newtonsoft.Json.JsonConvert.SerializeObject(value);
}

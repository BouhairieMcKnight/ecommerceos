namespace ECommerceOS.OcelotApi;

/// <summary>
/// ocelot.json addresses services by name on port 80, which ECS Service Connect resolves on AWS. Aspire runs them on
/// random local ports instead and passes the addresses as <c>services:{name}:http:0</c>; when those are present,
/// they replace the host and port of the matching routes.
/// </summary>
public static class AspireRoutes
{
    public static void UseAspireServiceAddresses(this ConfigurationManager configuration)
    {
        var overrides = new Dictionary<string, string?>();

        foreach (var target in configuration.GetSection("Routes").GetChildren()
                     .SelectMany(route => route.GetSection("DownstreamHostAndPorts").GetChildren()))
        {
            if (Uri.TryCreate(configuration[$"services:{target["Host"]}:http:0"], UriKind.Absolute, out var address))
            {
                overrides[$"{target.Path}:Host"] = address.Host;
                overrides[$"{target.Path}:Port"] = address.Port.ToString();
            }
        }

        configuration.AddInMemoryCollection(overrides);
    }
}

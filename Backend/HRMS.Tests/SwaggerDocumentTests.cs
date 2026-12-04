using System.Net;
using System.Text.Json;
using HRMS.Tests.TestSupport;
using Microsoft.Extensions.Configuration;

namespace HRMS.Tests;

public sealed class SwaggerDocumentTests
{
    [Fact]
    public async Task Development_document_exposes_import_files_as_multipart_uploads()
    {
        using var factory = new SwaggerApiFactory();
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/swagger/v1/swagger.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await using var body = await response.Content.ReadAsStreamAsync();
        using var document = await JsonDocument.ParseAsync(body);
        var root = document.RootElement;
        Assert.StartsWith("3.", root.GetProperty("openapi").GetString());
        Assert.Equal("v1", root.GetProperty("info").GetProperty("version").GetString());

        var paths = root.GetProperty("paths");
        string[] uploadPaths =
        [
            "/api/bank-import/validate",
            "/api/employees/bulk-upload/validate",
            "/api/employees/bulk-upload/prepare",
            "/api/master-import/{kind}/validate"
        ];
        foreach (var path in uploadPaths)
        {
            var properties = paths.GetProperty(path).GetProperty("post").GetProperty("requestBody")
                .GetProperty("content").GetProperty("multipart/form-data").GetProperty("schema").GetProperty("properties");
            var file = properties.GetProperty("file");
            Assert.Equal("string", file.GetProperty("type").GetString());
            Assert.Equal("binary", file.GetProperty("format").GetString());
            Assert.True(properties.TryGetProperty("mode", out _), $"The form mode was not documented for {path}.");
        }
    }

    private sealed class SwaggerApiFactory : HrmsApiFactory
    {
        protected override bool RequireInitialization => false;

        protected override void ConfigureTestConfiguration(IConfigurationBuilder configuration)
        {
            base.ConfigureTestConfiguration(configuration);
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:StartupMode"] = "Disabled"
            });
        }
    }
}

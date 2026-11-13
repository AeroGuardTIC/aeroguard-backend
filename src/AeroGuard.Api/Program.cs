var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

// RFC 7807 ProblemDetails for errors and empty error responses; no stack traces outside Development.
builder.Services.AddProblemDetails();

// Liveness only: no database probe until B1-DEV-DB is approved.
builder.Services.AddHealthChecks();

// EC-03 Option A: no authenticated FallbackPolicy until an approved authentication scheme exists
// (without a challenge handler it would return 500 instead of 401).

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();

// OpenAPI document is Development-only; never mapped in Production.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

app.UseAuthorization();

app.MapHealthChecks("/health");
app.MapControllers();

app.Run();

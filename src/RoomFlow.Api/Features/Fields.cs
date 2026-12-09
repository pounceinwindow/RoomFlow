using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RoomFlow.Core;

namespace RoomFlow.Api.Features;

public record FieldRequest(string Target, string Key, string Label, string Type, bool Required, string[] Options, string? ConditionKey, string? ConditionValue);

public static class FieldValidation
{
    public static IQueryable<FieldDefinition> Active(AppDbContext db, string target) =>
        db.Fields.AsNoTracking().Where(field => field.Target == target && field.IsActive);

    public static string? Check(IReadOnlyList<FieldDefinition> fields, Dictionary<string, JsonElement>? values)
    {
        values ??= [];
        foreach (var field in fields)
        {
            var visible = field.ConditionKey is null ||
                (values.TryGetValue(field.ConditionKey, out var condition) &&
                 string.Equals(condition.ToString(), field.ConditionValue, StringComparison.OrdinalIgnoreCase));
            if (!visible) continue;
            if (!values.TryGetValue(field.Key, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                if (field.Required) return $"Поле «{field.Label}» обязательно";
                continue;
            }
            var valid = field.Type switch
            {
                "text" => value.ValueKind == JsonValueKind.String && value.GetString()!.Length <= 500 &&
                    (!field.Required || !string.IsNullOrWhiteSpace(value.GetString())),
                "number" => value.ValueKind == JsonValueKind.Number,
                "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "date" => value.ValueKind == JsonValueKind.String && DateOnly.TryParse(value.GetString(), out _),
                "select" => value.ValueKind == JsonValueKind.String && field.Options.Contains(value.GetString()),
                _ => false
            };
            if (!valid) return $"Некорректное значение поля «{field.Label}»";
        }
        if (values.Keys.Any(key => fields.All(x => x.Key != key))) return "Форма содержит неизвестное поле";
        return null;
    }
}

public static class FieldFeatures
{
    public static void MapFields(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/fields").RequireAuthorization().WithTags("Custom fields");
        g.MapGet("/", async (string target, AppDbContext db, CacheService cache) =>
        {
            var version = await cache.Version("fields");
            var key = $"fields:{version}:{target}";
            var hit = await cache.Get<List<FieldDefinition>>(key);
            if (hit is not null) return hit;
            var fields = await FieldValidation.Active(db, target).OrderBy(x => x.Label).ToListAsync();
            await cache.Set(key, fields, TimeSpan.FromMinutes(5));
            return fields;
        });
        g.MapPost("/", async (FieldRequest r, AppDbContext db, CacheService cache) =>
        {
            if (!Valid(r)) return Results.BadRequest(new { error = "Некорректное определение поля" });
            var conditionError = await ValidateCondition(db, r);
            if (conditionError is not null) return Results.BadRequest(new { error = conditionError });
            if (await db.Fields.AnyAsync(x => x.Target == r.Target && x.Key == r.Key && x.IsActive)) return Results.Conflict();
            var version = (await db.Fields.Where(x => x.Target == r.Target && x.Key == r.Key)
                .MaxAsync(x => (int?)x.Version) ?? 0) + 1;
            var field = New(r, version); db.Fields.Add(field); await db.SaveChangesAsync(); await cache.Bump("fields");
            return Results.Created($"/api/fields/{field.Id}", field);
        }).RequireAuthorization("admin");
        g.MapPatch("/{id:guid}", async (Guid id, FieldRequest r, AppDbContext db, CacheService cache) =>
        {
            var old = await db.Fields.FindAsync(id);
            if (old is null) return Results.NotFound();
            if (!old.IsActive) return Results.Conflict(new { error = "Изменяйте только активную версию поля" });
            if (!Valid(r) || r.Target != old.Target || r.Key != old.Key) return Results.BadRequest();
            var conditionError = await ValidateCondition(db, r);
            if (conditionError is not null) return Results.BadRequest(new { error = conditionError });
            old.IsActive = false;
            var next = New(r, old.Version + 1); db.Fields.Add(next);
            await db.SaveChangesAsync(); await cache.Bump("fields");
            return Results.Ok(next);
        }).RequireAuthorization("admin");
        g.MapDelete("/{id:guid}", async (Guid id, AppDbContext db, CacheService cache) =>
        {
            var field = await db.Fields.FindAsync(id);
            if (field is null) return Results.NotFound();
            field.IsActive = false; await db.SaveChangesAsync(); await cache.Bump("fields");
            return Results.NoContent();
        }).RequireAuthorization("admin");
    }

    private static bool Valid(FieldRequest r) =>
        r.Target is "room" or "booking" &&
        r.Type is "text" or "number" or "boolean" or "date" or "select" &&
        System.Text.RegularExpressions.Regex.IsMatch(r.Key, "^[a-z][a-z0-9_]{1,39}$") &&
        !string.IsNullOrWhiteSpace(r.Label) && r.Label.Length <= 100 &&
        (r.Type != "select" || r.Options.Length is > 0 and <= 20) &&
        r.ConditionKey != r.Key;

    private static FieldDefinition New(FieldRequest r, int version) => new()
    {
        Target = r.Target, Key = r.Key, Label = r.Label, Type = r.Type,
        Required = r.Required, Options = r.Options, ConditionKey = r.ConditionKey,
        ConditionValue = r.ConditionValue, Version = version
    };

    private static async Task<string?> ValidateCondition(AppDbContext db, FieldRequest request)
    {
        if (request.ConditionKey is null && request.ConditionValue is null) return null;
        if (string.IsNullOrWhiteSpace(request.ConditionKey) || request.ConditionValue is null)
            return "Для условия нужны поле и значение";
        var dependency = await db.Fields.AsNoTracking().FirstOrDefaultAsync(x => x.Target == request.Target && x.Key == request.ConditionKey && x.IsActive);
        if (dependency is null) return "Поле условия не найдено";
        if (dependency.Type == "select" && !dependency.Options.Contains(request.ConditionValue))
            return "Значение условия отсутствует среди вариантов";
        if (dependency.Type == "boolean" && request.ConditionValue is not "true" and not "false")
            return "Для переключателя значение условия должно быть true или false";
        return null;
    }
}

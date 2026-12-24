using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Net.Http.Headers;
using Microsoft.OpenApi;

namespace Ryoiki.AspNetCore;

public static class OpenApiExtensions
{
    /// <summary>
    /// Describes IDs and value objects as the primitives they are on the wire, and names each feature's messages after it.
    /// </summary>
    public static OpenApiOptions AddRyoiki(this OpenApiOptions options)
    {
        var names = new ConcurrentDictionary<string, Type>();
        options.CreateSchemaReferenceId = info => SchemaName(info, names);
        return options.AddSchemaTransformer(async (schema, context, token) =>
        {
            var type = Nullable.GetUnderlyingType(context.JsonTypeInfo.Type) ?? context.JsonTypeInfo.Type;
            if (Primitive(type) is { } primitive)
            {
                (schema.Type, schema.Format) = Describe(primitive);
                Limit(schema, type);
            }
            else if (type.IsGenericType && type.GetGenericTypeDefinition() is var list
                && (list == typeof(NonEmpty<>) || list == typeof(EntityList<>)))
            {
                schema.Type = JsonSchemaType.Array;
                schema.MinItems = list == typeof(NonEmpty<>) ? 1 : null;
                schema.Items = await context.GetOrCreateSchemaAsync(type.GetGenericArguments()[0], null, token);
            }
        });
    }

    /// <summary>
    /// Publishes the rules of a value, unless it has a <c>Normalize</c> method: that one accepts input which breaks them.
    /// </summary>
    private static void Limit(OpenApiSchema schema, Type type)
    {
        const BindingFlags own = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        if (type.GetCustomAttribute<ValueAttribute>() is not { } rules || type.GetMethod("Normalize", own) is not null)
        {
            return;
        }

        if (schema.Type == JsonSchemaType.String && Primitive(type) == typeof(string))
        {
            schema.MinLength = rules.MinLength > 0 ? rules.MinLength : null;
            schema.MaxLength = rules.MaxLength > 0 ? rules.MaxLength : null;
            schema.Pattern = IsPortable(rules.Pattern) ? rules.Pattern : null;
        }
        else if (schema.Type is JsonSchemaType.Integer or JsonSchemaType.Number)
        {
            schema.Minimum = Bound(rules.Min);
            schema.Maximum = Bound(rules.Max);
        }

        static string? Bound(double value) =>
            decimal.TryParse(value.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var exact)
                ? exact.ToString(CultureInfo.InvariantCulture)
                : null;
    }

    /// <summary>Clients read a pattern as JavaScript does, which lacks some of what .NET understands.</summary>
    private static bool IsPortable(string? pattern)
    {
        if (pattern is null || Regex.IsMatch(pattern, @"\\[AzZG]|\(\?[^:=!]"))
        {
            return false;
        }

        try
        {
            _ = new Regex(pattern, RegexOptions.ECMAScript);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>By default all nested types called Command would share one schema, and so would every list of an Item.</summary>
    private static string? SchemaName(JsonTypeInfo info, ConcurrentDictionary<string, Type> names)
    {
        if (OpenApiOptions.CreateDefaultSchemaReferenceId(info) is null)
        {
            return null;
        }

        var name = FullName(info.Type);
        return names.GetOrAdd(name, info.Type) == info.Type ? name : $"{info.Type.Namespace?.Replace(".", "")}{name}";
    }

    /// <summary>The name with those of the types around it and inside of it, such as <c>PageOfListOrdersItem</c>.</summary>
    private static string FullName(Type type)
    {
        if (type.IsArray)
        {
            return $"ArrayOf{FullName(type.GetElementType()!)}";
        }

        var name = type.Name.Split('`')[0];
        for (var outer = type.DeclaringType; outer is not null; outer = outer.DeclaringType)
        {
            name = outer.Name.Split('`')[0] + name;
        }

        return type.IsGenericType ? $"{name}Of{string.Join("And", type.GetGenericArguments().Select(FullName))}" : name;
    }

    private static Type? Primitive(Type type)
    {
        foreach (var contract in type.GetInterfaces().Where(contract => contract.IsGenericType))
        {
            var definition = contract.GetGenericTypeDefinition();
            if (definition == typeof(IId<>))
            {
                return typeof(Guid);
            }

            if (definition == typeof(IValue<,>))
            {
                return contract.GetGenericArguments()[1];
            }
        }

        return null;
    }

    private static (JsonSchemaType Type, string? Format) Describe(Type primitive) => Type.GetTypeCode(primitive) switch
    {
        TypeCode.Boolean => (JsonSchemaType.Boolean, null),
        >= TypeCode.SByte and <= TypeCode.UInt32 => (JsonSchemaType.Integer, "int32"),
        TypeCode.Int64 or TypeCode.UInt64 => (JsonSchemaType.Integer, "int64"),
        TypeCode.Single or TypeCode.Double or TypeCode.Decimal => (JsonSchemaType.Number, "double"),
        _ when primitive == typeof(Guid) => (JsonSchemaType.String, "uuid"),
        _ when primitive == typeof(DateTimeOffset) => (JsonSchemaType.String, "date-time"),
        _ when primitive == typeof(DateOnly) => (JsonSchemaType.String, "date"),
        _ => (JsonSchemaType.String, null),
    };
}

internal static class FeatureDescriptions
{
    /// <summary>
    /// Endpoints built from a request delegate are invisible to OpenAPI until they carry a method. This one has no
    /// parameters; the transformer adds those of the message.
    /// </summary>
    public static void Describe<TMessage, TResponse>(
        IEndpointConventionBuilder endpoint, bool hasBody, string verb, EndpointOptions<TMessage, TResponse>? options)
        where TMessage : notnull
        where TResponse : notnull
    {
        endpoint.WithMetadata(((Delegate)Shape).Method);
        var parameters = typeof(TMessage).GetConstructors()
            .Select(constructor => constructor.GetParameters()).OrderByDescending(all => all.Length).FirstOrDefault() ?? [];

        if (hasBody && parameters.Length > 0)
        {
            endpoint.WithMetadata(new AcceptsMetadata(["application/json"], typeof(TMessage)));
        }

        endpoint.WithMetadata(typeof(TResponse) == typeof(Success)
            ? new ProducesResponseTypeMetadata(StatusCodes.Status204NoContent, typeof(void))
            : new ProducesResponseTypeMetadata(StatusCodes.Status200OK, typeof(TResponse), ["application/json"]));
        if (options?.ETag is not null && verb == "GET")
        {
            endpoint.WithMetadata(new ProducesResponseTypeMetadata(StatusCodes.Status304NotModified, typeof(void)));
        }

        if (options?.Check is not null && typeof(TResponse) != typeof(Success))
        {
            endpoint.WithMetadata(new ProducesResponseTypeMetadata(StatusCodes.Status204NoContent, typeof(void)));
        }

        endpoint.WithMetadata(new ProducesResponseTypeMetadata(
            StatusCodes.Status400BadRequest, typeof(HttpValidationProblemDetails), ["application/problem+json"]));

        endpoint.AddOpenApiOperationTransformer(async (operation, context, token) =>
        {
            var route = context.Description.RelativePath ?? "";
            List<string> elsewhere = [], optional = [];
            operation.Parameters ??= [];
            foreach (var parameter in parameters)
            {
                var name = JsonNamingPolicy.CamelCase.ConvertName(parameter.Name!);
                if (Has<IfMatchAttribute>(parameter))
                {
                    elsewhere.Add(name);
                    Header(HeaderNames.IfMatch, !IsOptional(parameter), "The ETag of what the caller has seen. If it is another one by now, the answer is 412.");
                    continue;
                }

                var isRoute = Regex.IsMatch(route, $@"\{{\*{{0,2}}{name}\b", RegexOptions.IgnoreCase);
                (isRoute ? elsewhere : IsOptional(parameter) ? optional : []).Add(name);

                if (isRoute || !hasBody)
                {
                    operation.Parameters.Add(new OpenApiParameter
                    {
                        Name = name,
                        In = isRoute ? ParameterLocation.Path : ParameterLocation.Query,
                        Required = isRoute || !IsOptional(parameter),
                        Schema = await context.GetOrCreateSchemaAsync(parameter.ParameterType, null, token),
                    });
                }
            }

            operation.RequestBody = hasBody && parameters.Length > elsewhere.Count
                ? await Body(typeof(TMessage), elsewhere, optional, context, token)
                : null;
            operation.Responses ??= [];
            Extras();
            operation.Responses["default"] = new OpenApiResponse
            {
                Description = "Any other problem. Its code says which.",
                Content = new Dictionary<string, IOpenApiMediaType>
                {
                    ["application/problem+json"] = new OpenApiMediaType
                    {
                        Schema = await context.GetOrCreateSchemaAsync(typeof(ProblemDetails), null, token),
                    },
                },
            };

            void Extras()
            {
                if (options?.Once is not null)
                {
                    Header(RequestReader.KeyHeader, true, "Chosen by the client. A request that is repeated with the same one gets the answer to the first.");
                }

                if (options?.Check is not null)
                {
                    operation.Parameters.Add(new OpenApiParameter
                    {
                        Name = RequestReader.CheckName,
                        In = ParameterLocation.Query,
                        Description = "Only checks the request. The answer is 204, or the error that the real request would get.",
                        Schema = new OpenApiSchema { Type = JsonSchemaType.Boolean },
                    });
                }

                if (options?.ETag is null)
                {
                    return;
                }

                if (verb == "GET")
                {
                    Header(HeaderNames.IfNoneMatch, false, "The ETag of what the caller has. If it is still the same, the answer is 304.");
                }

                if (operation.Responses["200"] is OpenApiResponse response)
                {
                    response.Headers ??= new Dictionary<string, IOpenApiHeader>();
                    response.Headers[HeaderNames.ETag] = new OpenApiHeader { Schema = new OpenApiSchema { Type = JsonSchemaType.String } };
                }
            }

            void Header(string name, bool isRequired, string description) => operation.Parameters.Add(new OpenApiParameter
            {
                Name = name,
                In = ParameterLocation.Header,
                Required = isRequired,
                Description = description,
                Schema = new OpenApiSchema { Type = JsonSchemaType.String },
            });
        });
    }

    /// <summary>On a record an attribute is usually written on the parameter, but can also be on the property that it makes.</summary>
    private static bool Has<TAttribute>(ParameterInfo parameter) where TAttribute : Attribute =>
        parameter.IsDefined(typeof(TAttribute)) || parameter.Member.DeclaringType!.GetProperty(parameter.Name!)?.IsDefined(typeof(TAttribute)) == true;

    /// <summary>The message without what the route or a header already says.</summary>
    private static async Task<OpenApiRequestBody> Body(
        Type message, List<string> elsewhere, List<string> optional, OpenApiOperationTransformerContext context, CancellationToken token)
    {
        var schema = await context.GetOrCreateSchemaAsync(message, null, token);
        foreach (var name in elsewhere)
        {
            schema.Properties?.Remove(name);
        }

        schema.Required?.ExceptWith([.. elsewhere, .. optional]);

        return new OpenApiRequestBody
        {
            Required = schema.Required is { Count: > 0 },
            Content = new Dictionary<string, IOpenApiMediaType> { ["application/json"] = new OpenApiMediaType { Schema = schema } },
        };
    }

    private static bool IsOptional(ParameterInfo parameter) => parameter.HasDefaultValue
        || Nullable.GetUnderlyingType(parameter.ParameterType) is not null
        || new NullabilityInfoContext().Create(parameter).WriteState == NullabilityState.Nullable;

    private static void Shape()
    {
    }
}

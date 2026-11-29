using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Guardian.Core;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Guardian.Cli;

internal static class RequestBodyCompatibility
{
    private const string ClosedObject = "request-body-additional-properties-disallowed";
    private const string NarrowedAdditional = "request-body-additional-properties-narrowed";
    private const string NarrowedProperty = "request-body-optional-property-narrowed";
    private const string Unproven = "request-body-compatibility-unproven";
    private const string WidenedResponse = "response-body-additional-properties-widened";
    private const string ResponseUnproven = "response-body-compatibility-unproven";
    private static readonly Regex PathParameter = new(@"\{[^{}]+\}");
    private static readonly string[] Methods = ["get", "put", "post", "delete", "options", "head", "patch", "trace"];

    internal static IReadOnlyList<ContractFinding> Compare(SpecDocument baseline, SpecDocument candidate)
    {
        if (baseline.Bytes.AsSpan().SequenceEqual(candidate.Bytes))
        {
            return [];
        }

        try
        {
            return new Comparison(Read(baseline), Read(candidate)).FindChanges();
        }
        catch (Exception error) when (error is JsonException or YamlException or ArgumentException or InvalidOperationException)
        {
            throw new EngineException("Could not inspect the validated request and response body schemas.");
        }
    }

    private sealed class Comparison(JsonObject baseline, JsonObject candidate)
    {
        private readonly List<ContractFinding> _findings = [];
        private readonly HashSet<(JsonObject, JsonObject)> _ancestors = [];
        private readonly bool _openApi31 = baseline["openapi"]?.GetValue<string>()
            .StartsWith("3.1.", StringComparison.Ordinal) == true;
        private int _visited;

        internal IReadOnlyList<ContractFinding> FindChanges()
        {
            CompareNotificationContract(baseline["webhooks"], candidate["webhooks"],
                "webhook-compatibility-unproven", "webhooks", "webhooks");
            if (baseline["paths"] is not JsonObject before || candidate["paths"] is not JsonObject after)
            {
                return _findings;
            }

            var routes = after.Where(entry => entry.Key.StartsWith('/'))
                .ToLookup(entry => PathParameter.Replace(entry.Key, "{}"), StringComparer.Ordinal);
            foreach (var (path, baselineItem) in before.Where(entry => entry.Key.StartsWith('/')))
            {
                var candidateItem = after[path];
                if (candidateItem is null)
                {
                    var matches = routes[PathParameter.Replace(path, "{}")].Take(2).ToArray();
                    candidateItem = matches.Length == 1 ? matches[0].Value : null;
                }

                var oldPath = Resolve(baseline, baselineItem);
                var newPath = Resolve(candidate, candidateItem);
                foreach (var method in Methods)
                {
                    var oldOperation = oldPath?[method] as JsonObject;
                    var newOperation = newPath?[method] as JsonObject;
                    if (oldOperation is null || newOperation is null)
                    {
                        continue;
                    }
                    var verb = method.ToUpperInvariant();
                    CompareParameters(oldPath, newPath, oldOperation, newOperation, verb, path);
                    CompareNotificationContract(oldOperation["callbacks"], newOperation["callbacks"],
                        "callback-compatibility-unproven", "paths", "callbacks", verb, path);
                    CompareResponses(oldOperation["responses"], newOperation["responses"], verb, path);
                    var oldBody = oldOperation["requestBody"];
                    var newBody = newOperation["requestBody"];
                    if (Resolve(baseline, oldBody)?["content"] is not JsonObject oldContent
                        || Resolve(candidate, newBody)?["content"] is not JsonObject newContent)
                    {
                        continue;
                    }
                    foreach (var (mediaType, oldMedia) in oldContent)
                    {
                        CompareSchema((oldMedia as JsonObject)?["schema"], (newContent[mediaType] as JsonObject)?["schema"],
                            verb, path, mediaType, "#", 0);
                    }
                }
            }
            return _findings;
        }

        private void CompareParameters(JsonObject? oldPath, JsonObject? newPath,
            JsonObject oldOperation, JsonObject newOperation, string method, string path)
        {
            var parameters = ReadParameters(candidate, newPath, newOperation);
            foreach (var ((location, name), oldParameter) in ReadParameters(baseline, oldPath, oldOperation))
            {
                if (parameters.TryGetValue((location, name), out var newParameter))
                {
                    CompareAttachedSchemas(oldParameter, newParameter, "request-parameter-compatibility-unproven",
                        $"parameter {location} {name}", method, path);
                }
            }
        }

        private static Dictionary<(string Location, string Name), JsonObject> ReadParameters(
            JsonObject document, JsonObject? path, JsonObject operation)
        {
            var parameters = new Dictionary<(string, string), JsonObject>();
            foreach (var list in new[] { path?["parameters"], operation["parameters"] }.OfType<JsonArray>())
            {
                // Operation parameters override declarations inherited from the path.
                foreach (var node in list)
                {
                    if (Resolve(document, node) is { } parameter
                        && parameter["in"]?.GetValue<string>() is { } location
                        && parameter["name"]?.GetValue<string>() is { } name)
                    {
                        parameters[(location, location == "header" ? name.ToLowerInvariant() : name)] = parameter;
                    }
                }
            }
            return parameters;
        }

        private void CompareAttachedSchemas(JsonObject before, JsonObject after,
            string rule, string subject, string method, string path)
        {
            CompareAttachedSchema(before["schema"], after["schema"], rule, subject, method, path);
            if (before["content"] is JsonObject oldContent && after["content"] is JsonObject newContent)
            {
                foreach (var (mediaType, oldMedia) in oldContent)
                {
                    CompareAttachedSchema((oldMedia as JsonObject)?["schema"],
                        (newContent[mediaType] as JsonObject)?["schema"], rule, subject + " " + mediaType, method, path);
                }
            }
        }

        private void CompareAttachedSchema(JsonNode? before, JsonNode? after,
            string rule, string subject, string method, string path)
        {
            if (before is null || after is null)
            {
                return;
            }
            var oldShape = ValidationShape(baseline, before, [], 0);
            var newShape = ValidationShape(candidate, after, [], 0);
            if (!JsonNode.DeepEquals(oldShape, newShape)
                && (NeedsResponseFallback(oldShape) || NeedsResponseFallback(newShape)))
            {
                ReportUnproven(rule, "paths", subject, method, path);
            }
        }

        private void CompareNotificationContract(JsonNode? before, JsonNode? after,
            string rule, string section, string subject, string? method = null, string? path = null)
        {
            if (before is null && after is null)
            {
                return;
            }
            if (!JsonNode.DeepEquals(ReferencedShape(baseline, before, [], 0), ReferencedShape(candidate, after, [], 0)))
            {
                ReportUnproven(rule, section, subject, method, path);
            }
        }

        private JsonNode? ReferencedShape(JsonObject document, JsonNode? node, HashSet<JsonObject> ancestors, int depth)
        {
            CheckBudget(depth);
            if (node is JsonArray list)
            {
                return new JsonArray(list.Select(value => ReferencedShape(document, value, ancestors, depth + 1)).ToArray());
            }
            if (node is not JsonObject obj)
            {
                return node?.DeepClone();
            }
            if (!ancestors.Add(obj))
            {
                return JsonValue.Create("$recursive");
            }
            var result = new JsonObject();
            foreach (var (key, value) in obj)
            {
                var target = key == "$ref" && value is JsonValue reference && reference.TryGetValue<string>(out var pointer)
                    ? ResolveReference(document, pointer) ?? value : value;
                result[key] = ReferencedShape(document, target, ancestors, depth + 1);
            }
            ancestors.Remove(obj);
            return result;
        }

        private void ReportUnproven(string rule, string section, string subject, string? method, string? path)
        {
            var fingerprint = FindingNormalizer.Fingerprint(
                ["guardian-finding-v1", "guardian", rule, section, method ?? "", path ?? "", subject]);
            _findings.Add(new(rule, FindingSeverity.UNKNOWN, method, path, section, null, null,
                $"Compatibility of {subject} could not be proven.", fingerprint));
        }

        private void CompareResponses(JsonNode? before, JsonNode? after, string method, string path)
        {
            if (before is not JsonObject prior || after is not JsonObject next)
            {
                return;
            }
            foreach (var (status, response) in prior)
            {
                if (status.StartsWith("x-", StringComparison.OrdinalIgnoreCase)
                    || Resolve(baseline, response) is not { } oldResponse
                    || Resolve(candidate, next[status]) is not { } newResponse)
                {
                    continue;
                }
                if (oldResponse["headers"] is JsonObject oldHeaders && newResponse["headers"] is JsonObject newHeaders)
                {
                    var headers = newHeaders.ToLookup(entry => entry.Key, StringComparer.OrdinalIgnoreCase);
                    foreach (var (name, raw) in oldHeaders)
                    {
                        if (Resolve(baseline, raw) is { } oldHeader
                            && Resolve(candidate, headers[name].FirstOrDefault().Value) is { } newHeader)
                        {
                            CompareAttachedSchemas(oldHeader, newHeader, "response-header-compatibility-unproven",
                                $"response {status} header {name.ToLowerInvariant()}", method, path);
                        }
                    }
                }
                if (oldResponse["content"] is not JsonObject oldContent || newResponse["content"] is not JsonObject newContent)
                {
                    continue;
                }
                foreach (var (mediaType, oldMedia) in oldContent)
                {
                    CompareResponseSchema((oldMedia as JsonObject)?["schema"],
                        (newContent[mediaType] as JsonObject)?["schema"], (method, path, status, mediaType), "#", 0);
                }
            }
        }

        private void CompareResponseSchema(JsonNode? before, JsonNode? after,
            (string Method, string Path, string Status, string MediaType) response, string location, int depth)
        {
            if (before is null || after is null)
            {
                return;
            }
            CheckBudget(depth);
            var oldSchema = Resolve(baseline, before, schema: true);
            var newSchema = Resolve(candidate, after, schema: true);
            if (IsBoolean(oldSchema?["writeOnly"], true) || IsBoolean(newSchema?["writeOnly"], true))
            {
                return;
            }
            if (oldSchema is null || newSchema is null
                || HasComplexConstraints(oldSchema, "writeOnly") || HasComplexConstraints(newSchema, "writeOnly"))
            {
                var oldShape = ValidationShape(baseline, before, [], 0);
                var newShape = ValidationShape(candidate, after, [], 0);
                if (!JsonNode.DeepEquals(oldShape, newShape)
                    && (NeedsResponseFallback(oldShape) || NeedsResponseFallback(newShape)))
                {
                    ResponseFinding(response, location, definite: false);
                }
                return;
            }
            if (!_ancestors.Add((oldSchema, newSchema)))
            {
                return;
            }
            if (AllowsType(oldSchema, "object") && AllowsType(newSchema, "object")
                && !HasConflictingPropertyBounds(newSchema))
            {
                var oldProperties = oldSchema["properties"] as JsonObject;
                var newProperties = newSchema["properties"] as JsonObject;
                if (HasUntrackedRequiredChange(newSchema, oldSchema, oldProperties))
                {
                    ResponseFinding(response, location + "/required", definite: false);
                }
                var required = (newSchema["required"] as JsonArray)?.Select(name => name!.GetValue<string>())
                    .Where(name => !IsBoolean(Resolve(candidate, newProperties?[name])?["writeOnly"], true)) ?? [];
                var hasAdditional = HasRoomForExtraProperty(newSchema, newProperties, candidate, "writeOnly")
                    || required.Any(name => oldProperties?[name] is null && newProperties?[name] is null);
                if (hasAdditional)
                {
                    var compatible = IsCompatible(oldSchema["additionalProperties"], newSchema["additionalProperties"], response: true);
                    if (compatible != true)
                    {
                        ResponseFinding(response, location + "/additionalProperties",
                            compatible == false && CanSatisfyRequired(newSchema, required, candidate));
                    }
                }
                if (oldProperties is not null && newProperties is not null)
                {
                    foreach (var (name, property) in oldProperties)
                    {
                        CompareResponseSchema(property, newProperties[name], response,
                            PropertyLocation(location, name), depth + 1);
                    }
                }
            }
            if (AllowsType(oldSchema, "array") && AllowsType(newSchema, "array"))
            {
                foreach (var (oldItem, newItem, segment) in ArrayItems(oldSchema, newSchema, response: true))
                {
                    CompareResponseSchema(oldItem, newItem, response, location + segment, depth + 1);
                }
            }
            _ancestors.Remove((oldSchema, newSchema));
        }

        private void ResponseFinding((string Method, string Path, string Status, string MediaType) response,
            string location, bool definite)
        {
            var (method, path, status, mediaType) = response;
            var rule = definite ? WidenedResponse : ResponseUnproven;
            var fingerprint = FindingNormalizer.Fingerprint(
                ["guardian-finding-v1", "guardian", rule, method, path, status, mediaType, location]);
            var message = definite ? "Additional properties can contain values the previous schema rejects."
                : "Compatibility of this changed response schema could not be proven.";
            _findings.Add(new(rule, definite ? FindingSeverity.ERR : FindingSeverity.UNKNOWN, method, path,
                "paths", null, null, $"{message} Response {status} {mediaType} at {location}.", fingerprint));
        }

        private void CompareSchema(JsonNode? before, JsonNode? after, string method, string path,
            string mediaType, string location, int depth)
        {
            if (before is null || after is null
                || IsBoolean((before as JsonObject)?["readOnly"], true)
                || IsBoolean((after as JsonObject)?["readOnly"], true))
            {
                return;
            }

            CheckBudget(depth);
            var oldSchema = Resolve(baseline, before, schema: true);
            var newSchema = Resolve(candidate, after, schema: true);
            if (oldSchema is null || newSchema is null
                || HasComplexConstraints(oldSchema) || HasComplexConstraints(newSchema))
            {
                if (!Equivalent(before, after))
                {
                    Finding(Unproven, FindingSeverity.UNKNOWN,
                        "Compatibility of this changed request schema could not be proven.",
                        method, path, mediaType, location);
                }
                return;
            }

            if (!_ancestors.Add((oldSchema, newSchema)))
            {
                return;
            }

            if (AllowsType(oldSchema, "object") && AllowsType(newSchema, "object")
                && !HasConflictingPropertyBounds(oldSchema))
            {
                var oldAdditional = oldSchema["additionalProperties"];
                var oldProperties = oldSchema["properties"] as JsonObject;
                var newProperties = newSchema["properties"] as JsonObject;
                if (HasUntrackedRequiredChange(oldSchema, newSchema, newProperties))
                {
                    Finding(Unproven, FindingSeverity.UNKNOWN,
                        "Compatibility of the changed required properties could not be proven.",
                        method, path, mediaType, location + "/required");
                }
                var hasRoom = HasRoomForExtraProperty(oldSchema, oldProperties);
                var required = (oldSchema["required"] as JsonArray)?.Select(name => name!.GetValue<string>()) ?? [];
                if (hasRoom || required.Any(name => oldProperties?[name] is null && newProperties?[name] is null))
                {
                    var newAdditional = newSchema["additionalProperties"];
                    var compatible = IsCompatible(oldAdditional, newAdditional);
                    if (compatible != true)
                    {
                        var closed = IsBoolean(newAdditional, false);
                        var definite = compatible == false && (closed || CanSatisfyRequired(oldSchema, required));
                        Finding(definite ? (closed ? ClosedObject : NarrowedAdditional) : Unproven,
                            definite ? FindingSeverity.ERR : FindingSeverity.UNKNOWN,
                            definite ? (closed ? "Additional properties are no longer allowed."
                                : "Additional properties reject previously allowed values.")
                                : "Compatibility of the changed additional-property schema could not be proven.",
                            method, path, mediaType, closed ? location : location + "/additionalProperties");
                    }
                }

                if (newProperties is not null)
                {
                    foreach (var (name, property) in newProperties)
                    {
                        if (oldProperties?.ContainsKey(name) == true || IsRequired(newSchema, name)
                            || IsBoolean((property as JsonObject)?["readOnly"], true)
                            || (!hasRoom && !IsRequired(oldSchema, name)))
                        {
                            continue;
                        }
                        var compatible = IsCompatible(oldAdditional, property);
                        if (compatible == true)
                        {
                            continue;
                        }
                        var definite = compatible == false && CanSatisfyRequired(oldSchema, required);
                        Finding(definite ? NarrowedProperty : Unproven,
                            definite ? FindingSeverity.ERR : FindingSeverity.UNKNOWN,
                            definite ? "The new optional property restricts previously allowed values."
                                : "Compatibility of the new optional property could not be proven.",
                            method, path, mediaType, PropertyLocation(location, name));
                    }
                }
                if (oldProperties is not null && newProperties is not null)
                {
                    foreach (var (name, property) in oldProperties)
                    {
                        CompareSchema(property, newProperties[name], method, path, mediaType,
                            PropertyLocation(location, name), depth + 1);
                    }
                }
            }
            if (AllowsType(oldSchema, "array") && AllowsType(newSchema, "array"))
            {
                foreach (var (oldItem, newItem, segment) in ArrayItems(oldSchema, newSchema, response: false))
                {
                    CompareSchema(oldItem, newItem, method, path, mediaType, location + segment, depth + 1);
                }
            }
            _ancestors.Remove((oldSchema, newSchema));
        }

        private IEnumerable<(JsonNode? Before, JsonNode? After, string Segment)> ArrayItems(
            JsonObject before, JsonObject after, bool response)
        {
            var source = response ? after : before;
            var limit = source["maxItems"] is JsonValue cap && cap.TryGetValue<int>(out var maximum)
                ? maximum : int.MaxValue;
            var required = source["minItems"] is JsonValue minimum && minimum.TryGetValue<int>(out var count)
                ? count : 0;
            if (limit == 0 || required > limit)
            {
                yield break;
            }
            if (!_openApi31)
            {
                yield return (before["items"], after["items"], "/items");
                yield break;
            }
            var left = before["prefixItems"] as JsonArray;
            var right = after["prefixItems"] as JsonArray;
            var prefixLength = Math.Max(left?.Count ?? 0, right?.Count ?? 0);
            var document = response ? candidate : baseline;
            var open = JsonValue.Create(true);
            var oldTail = before["items"] ?? open;
            var newTail = after["items"] ?? open;
            var sourcePrefix = response ? right : left;
            var sourceTail = response ? newTail : oldTail;
            if (sourcePrefix?.Take(required).Any(item => IsImpossibleItem(ResolveNode(document, item, schema: true))) == true
                || required > (sourcePrefix?.Count ?? 0)
                    && IsImpossibleItem(ResolveNode(document, sourceTail, schema: true)))
            {
                yield break;
            }
            for (var index = 0; index < Math.Min(prefixLength, limit); index++)
            {
                var oldItem = left is not null && index < left.Count ? left[index] : oldTail;
                var newItem = right is not null && index < right.Count ? right[index] : newTail;
                if (IsImpossibleItem(ResolveNode(document, response ? newItem : oldItem, schema: true)))
                {
                    // A valid source array cannot reach any later position either.
                    yield break;
                }
                yield return (oldItem, newItem, "/prefixItems/" + index.ToString(CultureInfo.InvariantCulture));
            }
            if (prefixLength < limit && !IsImpossibleItem(ResolveNode(document, response ? newTail : oldTail, schema: true)))
            {
                yield return (oldTail, newTail, "/items");
            }
        }

        private void CheckBudget(int depth)
        {
            if (depth > 64 || ++_visited > 65_536)
            {
                throw new EngineException("Request body compatibility analysis exceeded its schema traversal limit.");
            }
        }

        private void Finding(string rule, FindingSeverity severity, string message, string method, string path,
            string mediaType, string location)
        {
            var fingerprint = FindingNormalizer.Fingerprint(
                ["guardian-finding-v1", "guardian", rule, method, path, mediaType, location]);
            _findings.Add(new(rule, severity, method, path, "paths", null, null,
                $"{message} Request body {mediaType} at {location}.", fingerprint));
        }

        private bool HasRoomForExtraProperty(JsonObject schema, JsonObject? properties,
            JsonObject? document = null, string excluded = "readOnly")
        {
            if (schema["maxProperties"] is not JsonValue cap || !cap.TryGetValue<int>(out var maximum))
            {
                return true;
            }
            var occupied = (schema["required"] as JsonArray)?.Count(name => name is JsonValue key
                && key.TryGetValue<string>(out var value)
                && !IsBoolean(Resolve(document ?? baseline, properties?[value])?[excluded], true)) ?? 0;
            return occupied < maximum;
        }

        private bool Equivalent(JsonNode? before, JsonNode? after) =>
            JsonNode.DeepEquals(ValidationShape(baseline, before, [], 0), ValidationShape(candidate, after, [], 0));

        private bool? IsCompatible(JsonNode? before, JsonNode? after, bool response = false)
        {
            var oldDomain = ValueDomain(baseline, before);
            var newDomain = ValueDomain(candidate, after);
            if (response)
            {
                (oldDomain, newDomain) = (newDomain, oldDomain);
            }
            if (oldDomain == Domain.None || newDomain == Domain.Any)
            {
                return true;
            }
            if (oldDomain is { } accepted && newDomain is { } proposed)
            {
                return (accepted & ~proposed) == Domain.None;
            }
            return Equivalent(before, after) ? true : null;
        }

        private bool CanSatisfyRequired(JsonObject schema, IEnumerable<string> required, JsonObject? document = null)
        {
            if (schema["dependencies"] is not null || schema["dependentRequired"] is not null
                || HasConflictingPropertyBounds(schema))
            {
                return false;
            }
            return required.All(name =>
            {
                var restriction = (schema["properties"] as JsonObject)?[name] ?? schema["additionalProperties"];
                var domain = ValueDomain(document ?? baseline, restriction);
                if (domain is not null)
                {
                    return domain != Domain.None;
                }
                // A plain string enum also supplies a witness for a required field.
                var field = Resolve(document ?? baseline, restriction, schema: true);
                return field?["enum"] is JsonArray choices && IsString(field["type"], "string")
                    && field.All(pair => pair.Key is "type" or "enum" || IsAnnotation(pair.Key))
                    && choices.Any(choice => choice?.GetValueKind() == JsonValueKind.String);
            });
        }

        private JsonNode? ValidationShape(JsonObject document, JsonNode? node, HashSet<JsonObject> ancestors, int depth)
        {
            CheckBudget(depth);
            if (node is not JsonObject schema)
            {
                return node?.DeepClone();
            }
            if (!ancestors.Add(schema))
            {
                return JsonValue.Create("$recursive");
            }

            var target = schema["$ref"] is JsonValue reference && reference.TryGetValue<string>(out var pointer)
                ? ResolveReference(document, pointer) : null;
            // Follow a single hop so validation keywords beside an intermediate reference survive.
            if (target is not null && schema.All(field => field.Key == "$ref" || IsAnnotation(field.Key)))
            {
                var targetShape = ValidationShape(document, target, ancestors, depth + 1);
                ancestors.Remove(schema);
                return targetShape;
            }
            var shape = new JsonObject();
            foreach (var (key, value) in schema)
            {
                if (IsAnnotation(key))
                {
                    continue;
                }
                shape[key] = (key, value) switch
                {
                    ("$ref", _) when target is not null =>
                        ValidationShape(document, target, ancestors, depth + 1),
                    ("properties" or "patternProperties" or "dependentSchemas", JsonObject map) =>
                        new JsonObject(map.Select(item => KeyValuePair.Create(item.Key,
                            ValidationShape(document, item.Value, ancestors, depth + 1)))),
                    ("allOf" or "anyOf" or "oneOf", JsonArray branches) => new JsonArray(branches
                        .Select(item => ValidationShape(document, item, ancestors, depth + 1))
                        .OrderBy(item => Canonical(item)?.ToJsonString(), StringComparer.Ordinal).ToArray()),
                    ("required", JsonArray names) => new JsonArray(names
                        .OrderBy(name => name?.GetValue<string>(), StringComparer.Ordinal)
                        .Select(name => name?.DeepClone()).ToArray()),
                    ("prefixItems", JsonArray list) =>
                        new JsonArray(list.Select(item => ValidationShape(document, item, ancestors, depth + 1)).ToArray()),
                    ("items" or "additionalProperties" or "not" or "if" or "then" or "else" or "contains"
                       or "propertyNames" or "unevaluatedProperties" or "unevaluatedItems" or "additionalItems", _) =>
                        ValidationShape(document, value, ancestors, depth + 1),
                    _ => value?.DeepClone(),
                };
            }
            ancestors.Remove(schema);
            return shape;
        }

        private bool NeedsResponseFallback(JsonNode? shape)
        {
            return shape is JsonObject schema
                && (_openApi31 && (schema.ContainsKey("$ref") && schema.Count > 1
                        || schema.ContainsKey("if") && (schema.ContainsKey("then") || schema.ContainsKey("else")))
                    || schema.Any(field => field switch
                    {
                        ("additionalProperties" or "unevaluatedProperties" or "unevaluatedItems"
                         or "allOf" or "anyOf" or "oneOf" or "not" or "dependentSchemas" or "dependentRequired", _) => true,
                        ("required", JsonArray names) => names.Count > 0,
                        ("properties" or "patternProperties", JsonObject map) =>
                            map.Any(entry => NeedsResponseFallback(entry.Value)),
                        ("prefixItems", JsonArray branches) =>
                            branches.Any(NeedsResponseFallback),
                        ("$ref" or "items" or "if" or "then" or "else" or "contains"
                         or "propertyNames" or "additionalItems", _) =>
                            NeedsResponseFallback(field.Value),
                        _ => false,
                    }));
        }
    }

    private static bool IsImpossibleItem(JsonNode? item)
    {
        if (item is not JsonObject schema)
        {
            return IsBoolean(item, false);
        }
        var type = schema["type"];
        return HasConflictingPropertyBounds(schema)
            && IsString(type is JsonArray { Count: 1 } types ? types[0] : type, "object");
    }

    private static bool HasConflictingPropertyBounds(JsonObject schema) =>
        schema["minProperties"] is JsonValue minimum && schema["maxProperties"] is JsonValue maximum
        && minimum.TryGetValue<int>(out var min) && maximum.TryGetValue<int>(out var max) && min > max;

    private static JsonNode? Canonical(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => KeyValuePair.Create(pair.Key, Canonical(pair.Value)))),
        JsonArray list => new JsonArray(list.Select(Canonical).ToArray()),
        _ => node?.DeepClone(),
    };

    private static bool IsOpen(JsonNode? node) => node is null || IsBoolean(node, true);

    private static bool IsAnnotation(string key) =>
        key is "title" or "description" or "example" or "examples" or "externalDocs" or "$comment";

    [Flags]
    private enum Domain
    {
        None = 0, Null = 1, Bool = 2, String = 4, Integer = 8, Fraction = 16, Array = 32, Object = 64,
        Number = Integer | Fraction,
        Any = Null | Bool | String | Number | Array | Object,
    }

    private static Domain? ValueDomain(JsonObject document, JsonNode? node)
    {
        if (IsOpen(node))
        {
            return Domain.Any;
        }
        if (IsBoolean(node, false))
        {
            return Domain.None;
        }
        if (Resolve(document, node, schema: true) is not { } schema
            || schema.Any(pair => pair.Key is not ("type" or "nullable") && !IsAnnotation(pair.Key)))
        {
            return null;
        }
        var type = schema["type"];
        var domain = type switch
        {
            null => Domain.Any,
            JsonArray types => types.Aggregate((Domain?)Domain.None, (accepted, item) => accepted | TypeDomain(item)),
            _ => TypeDomain(type),
        };
        return type is JsonValue && IsBoolean(schema["nullable"], true)
            && document["openapi"]?.GetValue<string>().StartsWith("3.0.", StringComparison.Ordinal) == true
            ? domain | Domain.Null : domain;
    }

    private static Domain? TypeDomain(JsonNode? node) => (node as JsonValue)?.GetValue<string>() switch
    {
        "null" => Domain.Null,
        "boolean" => Domain.Bool,
        "string" => Domain.String,
        "integer" => Domain.Integer,
        "number" => Domain.Number,
        "object" => Domain.Object,
        "array" => Domain.Array,
        _ => null,
    };

    private static bool HasUntrackedRequiredChange(JsonObject source, JsonObject destination, JsonObject? properties) =>
        destination["required"] is JsonArray required && required.Any(item =>
            item is JsonValue value && value.TryGetValue<string>(out var name)
            && properties?.ContainsKey(name) != true && !IsRequired(source, name));

    private static bool IsRequired(JsonObject schema, string name) =>
        schema["required"] is JsonArray list && list.Any(item => IsString(item, name));

    private static string PropertyLocation(string location, string name) => location + "/properties/"
        + name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private static bool HasComplexConstraints(JsonObject schema, string excluded = "readOnly") => IsBoolean(schema[excluded], true)
        || schema.Any(field => field.Key is "allOf" or "oneOf" or "anyOf" or "not" or "if" or "then" or "else"
            or "const" or "enum" or "patternProperties" or "propertyNames" or "unevaluatedProperties"
            or "dependentSchemas" or "dependentRequired"
            || field.Key is "contains" or "unevaluatedItems" && AllowsType(schema, "array"));

    private static bool AllowsType(JsonObject schema, string type) => schema["type"] switch
    {
        null => true,
        JsonArray types => types.Any(value => IsString(value, type)),
        var value => IsString(value, type),
    };

    private static bool IsString(JsonNode? node, string expected) =>
        node is JsonValue scalar && scalar.TryGetValue<string>(out var actual) && actual == expected;

    private static bool IsBoolean(JsonNode? node, bool expected) =>
        node is JsonValue scalar && scalar.TryGetValue<bool>(out var actual) && actual == expected;

    private static JsonObject? Resolve(JsonObject document, JsonNode? node, bool schema = false) =>
        ResolveNode(document, node, schema) as JsonObject;

    private static JsonNode? ResolveNode(JsonObject document, JsonNode? node, bool schema = false)
    {
        HashSet<JsonObject>? chain = null;
        while (node is JsonObject current && current["$ref"] is JsonValue value
            && value.TryGetValue<string>(out var reference))
        {
            if (!(chain ??= []).Add(current)
                || (schema && current.Any(field => field.Key is not ("$ref" or "title" or "description" or "example" or "examples"))))
            {
                return null;
            }

            node = ResolveReference(document, reference);
        }
        return node;
    }

    private static JsonNode? ResolveReference(JsonObject document, string reference)
    {
        if (!reference.StartsWith("#/", StringComparison.Ordinal))
        {
            return null;
        }
        JsonNode? node = document;
        foreach (var segment in Uri.UnescapeDataString(reference[2..]).Split('/'))
        {
            var key = segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            node = node switch
            {
                JsonObject mapping => mapping[key],
                JsonArray sequence when (key.Length == 1 || !key.StartsWith('0'))
                    && int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                    && index < sequence.Count => sequence[index],
                _ => null,
            };
        }
        return node;
    }

    private static JsonObject Read(SpecDocument spec)
    {
        var text = Encoding.UTF8.GetString(spec.Bytes).TrimStart('\uFEFF');
        if (spec.Extension == ".json")
        {
            return JsonNode.Parse(text)!.AsObject();
        }

        var yaml = new YamlStream();
        using var reader = new StringReader(text);
        yaml.Load(reader);
        return ReadYaml(yaml.Documents[0].RootNode)!.AsObject();
    }

    private static JsonNode? ReadYaml(YamlNode node) => node switch
    {
        YamlMappingNode mapping => new JsonObject(mapping.Children.Select(entry =>
            KeyValuePair.Create(((YamlScalarNode)entry.Key).Value ?? "", ReadYaml(entry.Value)))),
        YamlSequenceNode sequence => new JsonArray(sequence.Children.Select(ReadYaml).ToArray()),
        YamlScalarNode { Style: ScalarStyle.Plain } scalar when bool.TryParse(scalar.Value, out var boolean) => JsonValue.Create(boolean),
        YamlScalarNode { Style: ScalarStyle.Plain } scalar
            when int.TryParse(scalar.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer)
            => JsonValue.Create(integer),
        YamlScalarNode scalar => JsonValue.Create(scalar.Value),
        _ => throw new EngineException("Could not read the validated YAML schema."),
    };
}

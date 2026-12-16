using Newtonsoft.Json.Linq;

namespace VSModToolkit.Core.Patches;

/// <summary>
/// Engine-faithful implementation of Vintage Story's Lib/Tavis.JsonPatch.dll + ModJsonPatchLoader semantics.
/// </summary>
public static class TavisJsonPatchEngine
{
    public static void Apply(JToken root, VsJsonPatch patch)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(patch);

        if (string.IsNullOrWhiteSpace(patch.Op))
        {
            throw new PatchApplicationException("Patch is missing 'op' property.");
        }

        if (string.IsNullOrWhiteSpace(patch.Path))
        {
            throw new PatchApplicationException($"Patch op '{patch.Op}' is missing 'path' property.");
        }

        var op = patch.Op.Trim().ToLowerInvariant();
        var pointer = ParsePointer(patch.Path);

        switch (op)
        {
            case "add":
                RequireValue(patch, "add");
                ApplyAddReplace(root, pointer, patch.Value!.DeepClone());
                break;

            case "addmerge":
                RequireValue(patch, "addmerge");
                ApplyAddMerge(root, pointer, patch.Value!.DeepClone());
                break;

            case "addeach":
                RequireValue(patch, "addeach");
                ApplyAddEach(root, pointer, patch.Value!.DeepClone());
                break;

            case "remove":
                ApplyRemove(root, pointer);
                break;

            case "replace":
                RequireValue(patch, "replace");
                ApplyReplace(root, pointer, patch.Value!.DeepClone());
                break;

            case "copy":
                ApplyCopy(root, patch, pointer);
                break;

            case "move":
                ApplyMove(root, patch, pointer);
                break;

            default:
                throw new PatchApplicationException(
                    $"Unsupported JsonPatch op '{patch.Op}'. Valid ops: add, addmerge, addeach, remove, replace, copy, move.");
        }
    }

    private static void RequireValue(VsJsonPatch patch, string opName)
    {
        if (patch.Value is null)
        {
            throw new PatchApplicationException($"Patch op '{opName}' requires a 'value' property.");
        }
    }

    private static void ApplyAddReplace(JToken root, ParsedPointer pointer, JToken value)
    {
        if (pointer.Tokens.Count == 0)
        {
            throw new PatchApplicationException("Cannot replace root document via 'add' with empty pointer.");
        }

        var parent = Find(root, pointer, skipLast: true);
        var last = pointer.Last;

        if (parent is JArray arr)
        {
            if (last == "-")
            {
                arr.Add(value);
                return;
            }

            if (int.TryParse(last, out var idx))
            {
                if (idx < 0 || idx > arr.Count)
                {
                    throw new PatchApplicationException($"Array index {idx} out of range (0..{arr.Count}) at '{pointer.Raw}'.");
                }
                arr.Insert(idx, value);
                return;
            }

            throw new PatchApplicationException($"Invalid array index '{last}' at '{pointer.Raw}'. Expected integer or '-'.");
        }

        if (parent is JObject obj)
        {
            obj[last] = value;
            return;
        }

        throw new PatchApplicationException($"Cannot apply 'add' to non-container token ({parent.Type}) at '{pointer.Raw}'.");
    }

    private static void ApplyAddMerge(JToken root, ParsedPointer pointer, JToken value)
    {
        if (pointer.Tokens.Count == 0)
        {
            if (root is JObject rootObj && value is JObject valObj)
            {
                rootObj.Merge(valObj);
                return;
            }
            throw new PatchApplicationException("Root 'addmerge' requires both target and value to be JSON objects.");
        }

        var parent = Find(root, pointer, skipLast: true);
        var last = pointer.Last;

        if (parent is JArray arr)
        {
            if (last == "-")
            {
                arr.Add(value);
                return;
            }

            if (int.TryParse(last, out var idx))
            {
                if (idx < 0 || idx > arr.Count)
                {
                    throw new PatchApplicationException($"Array index {idx} out of range (0..{arr.Count}) at '{pointer.Raw}'.");
                }
                arr.Insert(idx, value);
                return;
            }

            throw new PatchApplicationException($"Invalid array index '{last}' at '{pointer.Raw}'.");
        }

        if (parent is JObject obj)
        {
            var existing = obj[last];
            if (existing is JObject existingObj)
            {
                existingObj.Merge(value);
            }
            else if (existing is JArray existingArr)
            {
                if (value is not JArray toAppend)
                {
                    throw new PatchApplicationException($"addmerge onto existing array at '{pointer.Raw}' requires value to be a JSON array.");
                }
                foreach (var item in toAppend)
                {
                    existingArr.Add(item.DeepClone());
                }
            }
            else
            {
                obj[last] = value;
            }
            return;
        }

        throw new PatchApplicationException($"Cannot apply 'addmerge' to non-container token ({parent.Type}) at '{pointer.Raw}'.");
    }

    private static void ApplyAddEach(JToken root, ParsedPointer pointer, JToken value)
    {
        if (pointer.Tokens.Count == 0)
        {
            throw new PatchApplicationException("addeach path must end with an array index or '-' (e.g. '/behaviors/-').");
        }

        if (value is not JArray items)
        {
            throw new PatchApplicationException($"addeach requires 'value' to be a JSON array (got {value.Type}).");
        }

        var parent = Find(root, pointer, skipLast: true);
        if (parent is not JArray targetArr)
        {
            throw new PatchApplicationException(
                $"addeach target parent at '{pointer.Raw}' must be a JSON array (got {parent.Type}). Note: addeach path must end with an index or '-' (e.g. '/behaviors/-').");
        }

        var last = pointer.Last;
        if (last == "-")
        {
            foreach (var item in items)
            {
                targetArr.Add(item.DeepClone());
            }
            return;
        }

        if (int.TryParse(last, out var idx))
        {
            if (idx < 0 || idx > targetArr.Count)
            {
                throw new PatchApplicationException($"addeach array index {idx} out of range (0..{targetArr.Count}) at '{pointer.Raw}'.");
            }
            foreach (var item in items)
            {
                targetArr.Insert(idx++, item.DeepClone());
            }
            return;
        }

        throw new PatchApplicationException($"addeach path '{pointer.Raw}' must end with an array index or '-' (got '{last}').");
    }

    private static void ApplyRemove(JToken root, ParsedPointer pointer)
    {
        var target = Find(root, pointer, skipLast: false);
        if (target.Parent is JArray)
        {
            target.Remove();
        }
        else if (target.Parent is JProperty prop)
        {
            prop.Remove();
        }
        else
        {
            throw new PatchApplicationException($"Cannot remove root token at '{pointer.Raw}'.");
        }
    }

    private static void ApplyReplace(JToken root, ParsedPointer pointer, JToken value)
    {
        if (pointer.Tokens.Count == 0)
        {
            throw new PatchApplicationException("Cannot replace root document via 'replace' with empty pointer.");
        }

        var target = Find(root, pointer, skipLast: false);
        target.Replace(value);
    }

    private static void ApplyCopy(JToken root, VsJsonPatch patch, ParsedPointer pointer)
    {
        if (string.IsNullOrWhiteSpace(patch.FromPath))
        {
            throw new PatchApplicationException("Patch op 'copy' requires a 'fromPath' property.");
        }
        var fromPtr = ParsePointer(patch.FromPath);
        var cloned = Find(root, fromPtr, skipLast: false).DeepClone();
        ApplyAddMerge(root, pointer, cloned);
    }

    private static void ApplyMove(JToken root, VsJsonPatch patch, ParsedPointer pointer)
    {
        if (string.IsNullOrWhiteSpace(patch.FromPath))
        {
            throw new PatchApplicationException("Patch op 'move' requires a 'fromPath' property.");
        }
        var fromPtr = ParsePointer(patch.FromPath);
        var normTo = pointer.Normalized;
        var normFrom = fromPtr.Normalized;
        if (normTo.Equals(normFrom, StringComparison.Ordinal) ||
            normTo.StartsWith(normFrom + "/", StringComparison.Ordinal))
        {
            throw new PatchApplicationException($"To path '{patch.Path}' cannot be below from path '{patch.FromPath}'.");
        }

        var cloned = Find(root, fromPtr, skipLast: false).DeepClone();
        ApplyAddMerge(root, pointer, cloned);
        ApplyRemove(root, fromPtr);
    }

    private static JToken Find(JToken root, ParsedPointer pointer, bool skipLast)
    {
        var current = root;
        var depth = pointer.Tokens.Count - (skipLast ? 1 : 0);

        for (int i = 0; i < depth; i++)
        {
            var seg = pointer.Tokens[i];
            JToken? next = null;
            Exception? inner = null;

            try
            {
                if (current is JArray arr)
                {
                    if (int.TryParse(seg, out var idx) && idx >= 0 && idx < arr.Count)
                    {
                        next = arr[idx];
                    }
                }
                else if (current is JObject obj)
                {
                    next = obj[seg];
                }
            }
            catch (Exception ex)
            {
                inner = ex;
            }

            if (next is null)
            {
                if (i == 0)
                {
                    throw new PatchPathNotFoundException(
                        $"Path '{pointer.Raw}' not found: no element '{seg}' at root.", inner);
                }

                var traversed = "/" + string.Join("/", pointer.Tokens.Take(i));
                throw new PatchPathNotFoundException(
                    $"Path '{pointer.Raw}' not found: traversed until '{traversed}', then '{seg}' did not exist.", inner);
            }

            current = next;
        }

        return current;
    }

    private static ParsedPointer ParsePointer(string raw)
    {
        if (raw == "")
        {
            return new ParsedPointer(raw, Array.Empty<string>());
        }

        if (!raw.StartsWith('/'))
        {
            throw new PatchApplicationException($"Invalid JSON pointer '{raw}': must start with '/'.");
        }

        var tokens = raw.Split('/')
            .Skip(1)
            .Select(DecodeSegment)
            .ToArray();
        return new ParsedPointer(raw, tokens);
    }

    private static string DecodeSegment(string segment)
    {
        string unescaped;
        try
        {
            unescaped = Uri.UnescapeDataString(segment);
        }
        catch
        {
            unescaped = segment;
        }
        return unescaped.Replace("~1", "/").Replace("~0", "~");
    }

    private sealed record ParsedPointer(string Raw, IReadOnlyList<string> Tokens)
    {
        public string Last => Tokens[^1];
        public string Normalized => Tokens.Count == 0 ? "" : "/" + string.Join("/", Tokens);
    }
}

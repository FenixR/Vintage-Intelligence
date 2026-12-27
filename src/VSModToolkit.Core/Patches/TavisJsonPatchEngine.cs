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
            throw new PatchApplicationException("Patch is missing 'op' property.");
        if (patch.Path is null || (patch.Path.Length > 0 && string.IsNullOrWhiteSpace(patch.Path)))
            throw new PatchApplicationException($"Patch op '{patch.Op}' is missing 'path' property.");

        var op = patch.Op.Trim().ToLowerInvariant();
        var pointer = ParsePointer(patch.Path);
        DispatchOp(root, patch, op, pointer);
    }

    private static void DispatchOp(JToken root, VsJsonPatch patch, string op, ParsedPointer pointer)
    {
        switch (op)
        {
            case "add":
                ApplyAddReplace(root, pointer, RequireValue(patch, "add").DeepClone());
                break;
            case "addmerge":
                ApplyAddMerge(root, pointer, RequireValue(patch, "addmerge").DeepClone());
                break;
            case "addeach":
                ApplyAddEach(root, pointer, RequireValue(patch, "addeach").DeepClone());
                break;
            case "remove":
                ApplyRemove(root, pointer);
                break;
            case "replace":
                ApplyReplace(root, pointer, RequireValue(patch, "replace").DeepClone());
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

    private static JToken RequireValue(VsJsonPatch patch, string opName) =>
        patch.Value ?? throw new PatchApplicationException($"Patch op '{opName}' requires a 'value' property.");

    private static void ApplyAddReplace(JToken root, ParsedPointer pointer, JToken value)
    {
        if (pointer.Tokens.Count == 0)
            throw new PatchApplicationException("Cannot replace root document via 'add' with empty pointer.");

        var parent = Find(root, pointer, skipLast: true);
        if (parent is JArray arr)
        {
            InsertIntoArray(arr, pointer, value);
            return;
        }
        if (parent is JObject obj)
        {
            obj[pointer.Last] = value;
            return;
        }
        throw new PatchApplicationException($"Cannot apply 'add' to non-container token ({parent.Type}) at '{pointer.Raw}'.");
    }

    private static void ApplyAddMerge(JToken root, ParsedPointer pointer, JToken value)
    {
        if (pointer.Tokens.Count == 0)
        {
            MergeRoot(root, value);
            return;
        }

        var parent = Find(root, pointer, skipLast: true);
        if (parent is JArray arr)
        {
            InsertIntoArray(arr, pointer, value);
            return;
        }
        if (parent is JObject obj)
        {
            MergeObjectProperty(obj, pointer, value);
            return;
        }
        throw new PatchApplicationException($"Cannot apply 'addmerge' to non-container token ({parent.Type}) at '{pointer.Raw}'.");
    }

    private static void MergeRoot(JToken root, JToken value)
    {
        if (root is JObject rootObj && value is JObject valObj)
        {
            rootObj.Merge(valObj);
            return;
        }
        throw new PatchApplicationException("Root 'addmerge' requires both target and value to be JSON objects.");
    }

    private static void MergeObjectProperty(JObject obj, ParsedPointer pointer, JToken value)
    {
        var existing = obj[pointer.Last];
        if (existing is JObject existingObj)
        {
            existingObj.Merge(value);
            return;
        }
        if (existing is JArray existingArr)
        {
            if (value is not JArray toAppend)
                throw new PatchApplicationException($"addmerge onto existing array at '{pointer.Raw}' requires value to be a JSON array.");
            foreach (var item in toAppend)
                existingArr.Add(item.DeepClone());
            return;
        }
        obj[pointer.Last] = value;
    }

    private static void ApplyAddEach(JToken root, ParsedPointer pointer, JToken value)
    {
        if (pointer.Tokens.Count == 0)
            throw new PatchApplicationException("addeach path must end with an array index or '-' (e.g. '/behaviors/-').");
        if (value is not JArray items)
            throw new PatchApplicationException($"addeach requires 'value' to be a JSON array (got {value.Type}).");

        var parent = Find(root, pointer, skipLast: true);
        if (parent is not JArray targetArr)
            throw new PatchApplicationException(
                $"addeach target parent at '{pointer.Raw}' must be a JSON array (got {parent.Type}). Note: addeach path must end with an index or '-' (e.g. '/behaviors/-').");

        InsertManyIntoArray(targetArr, pointer, items);
    }

    private static void InsertIntoArray(JArray arr, ParsedPointer pointer, JToken value)
    {
        var last = pointer.Last;
        if (last == "-")
        {
            arr.Add(value);
            return;
        }
        var idx = ParseInsertIndex(arr.Count, last, pointer.Raw, "Invalid array index");
        arr.Insert(idx, value);
    }

    private static void InsertManyIntoArray(JArray arr, ParsedPointer pointer, JArray items)
    {
        var last = pointer.Last;
        if (last == "-")
        {
            foreach (var item in items) arr.Add(item.DeepClone());
            return;
        }
        var idx = ParseInsertIndex(arr.Count, last, pointer.Raw, "addeach path must end with an array index or '-'");
        foreach (var item in items) arr.Insert(idx++, item.DeepClone());
    }

    private static int ParseInsertIndex(int count, string last, string rawPointer, string invalidMessage)
    {
        if (!int.TryParse(last, out var idx))
            throw new PatchApplicationException($"{invalidMessage} ('{last}') at '{rawPointer}'.");
        if (idx < 0 || idx > count)
            throw new PatchApplicationException($"Array index {idx} out of range (0..{count}) at '{rawPointer}'.");
        return idx;
    }

    private static void ApplyRemove(JToken root, ParsedPointer pointer)
    {
        var target = Find(root, pointer, skipLast: false);
        if (target.Parent is JArray) target.Remove();
        else if (target.Parent is JProperty prop) prop.Remove();
        else throw new PatchApplicationException($"Cannot remove root token at '{pointer.Raw}'.");
    }

    private static void ApplyReplace(JToken root, ParsedPointer pointer, JToken value)
    {
        if (pointer.Tokens.Count == 0)
            throw new PatchApplicationException("Cannot replace root document via 'replace' with empty pointer.");
        Find(root, pointer, skipLast: false).Replace(value);
    }

    private static void ApplyCopy(JToken root, VsJsonPatch patch, ParsedPointer pointer)
    {
        if (string.IsNullOrWhiteSpace(patch.FromPath))
            throw new PatchApplicationException("Patch op 'copy' requires a 'fromPath' property.");
        var cloned = Find(root, ParsePointer(patch.FromPath), skipLast: false).DeepClone();
        ApplyAddMerge(root, pointer, cloned);
    }

    private static void ApplyMove(JToken root, VsJsonPatch patch, ParsedPointer pointer)
    {
        if (string.IsNullOrWhiteSpace(patch.FromPath))
            throw new PatchApplicationException("Patch op 'move' requires a 'fromPath' property.");
        var fromPtr = ParsePointer(patch.FromPath);
        if (pointer.Normalized.Equals(fromPtr.Normalized, StringComparison.Ordinal) ||
            pointer.Normalized.StartsWith(fromPtr.Normalized + "/", StringComparison.Ordinal))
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
            var (next, inner) = TryStepChild(current, seg);
            if (next is null) throw BuildNotFoundException(pointer, i, seg, inner);
            current = next;
        }
        return current;
    }

    private static (JToken? Next, Exception? Inner) TryStepChild(JToken current, string seg)
    {
        try
        {
            if (current is JArray arr)
                return (TryGetArrayItem(arr, seg), null);
            if (current is JObject obj)
                return (obj[seg], null);
        }
        catch (Exception ex)
        {
            return (null, ex);
        }
        return (null, null);
    }

    private static JToken? TryGetArrayItem(JArray arr, string seg) =>
        int.TryParse(seg, out var idx) && idx >= 0 && idx < arr.Count ? arr[idx] : null;

    private static PatchPathNotFoundException BuildNotFoundException(ParsedPointer pointer, int i, string seg, Exception? inner)
    {
        if (i == 0)
            return new PatchPathNotFoundException($"Path '{pointer.Raw}' not found: no element '{seg}' at root.", inner);
        var traversed = "/" + string.Join("/", pointer.Tokens.Take(i));
        return new PatchPathNotFoundException($"Path '{pointer.Raw}' not found: traversed until '{traversed}', then '{seg}' did not exist.", inner);
    }

    private static ParsedPointer ParsePointer(string raw)
    {
        if (raw == "") return new ParsedPointer(raw, Array.Empty<string>());
        if (!raw.StartsWith('/'))
            throw new PatchApplicationException($"Invalid JSON pointer '{raw}': must start with '/'.");
        return new ParsedPointer(raw, raw.Split('/').Skip(1).Select(DecodeSegment).ToArray());
    }

    private static string DecodeSegment(string segment)
    {
        string unescaped;
        try { unescaped = Uri.UnescapeDataString(segment); }
        catch { unescaped = segment; }
        return unescaped.Replace("~1", "/").Replace("~0", "~");
    }

    private sealed record ParsedPointer(string Raw, IReadOnlyList<string> Tokens)
    {
        public string Last => Tokens[^1];
        public string Normalized => Tokens.Count == 0 ? "" : "/" + string.Join("/", Tokens);
    }
}

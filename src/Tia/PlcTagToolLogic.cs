using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace TiaOpennessMcp.Tia
{
    /// <summary>
    /// Pure input checks and decisions for the PLC tag tools (create, update, delete, move, batch).
    /// No Siemens types, so the rules are testable offline.
    /// </summary>
    public static class PlcTagToolLogic
    {
        public static readonly IReadOnlyList<string> Actions = new[] { "create", "update", "delete", "move" };
        public static readonly IReadOnlyList<string> OnReferencedValues = new[] { "fail", "ignore" };

        // %I1.5, %Q0.0, %M10.7 (bit) or %IB2, %QW64, %MD100, %IL8 (byte/word/dword/lword); German mnemonics E/A are accepted too.
        private static readonly Regex AddressPattern = new Regex(
            @"^%[IQMEA](\d+\.[0-7]|[BWDL]\d+)$",
            RegexOptions.CultureInvariant);

        /// <summary>
        /// Normalizes a logical address to TIA's form: surrounding whitespace removed, upper case, leading '%'.
        /// Returns null and an error for anything that is not a bit, byte, word, dword or lword address of I, Q or M.
        /// </summary>
        public static string? NormalizeLogicalAddress(string? address, out string? error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(address))
            {
                error = "logical_address must be a non-empty address such as %I1.5, %QW64 or %MD100.";
                return null;
            }

            string normalized = address!.Trim().ToUpperInvariant();
            if (!normalized.StartsWith("%", StringComparison.Ordinal))
                normalized = "%" + normalized;
            if (!AddressPattern.IsMatch(normalized))
            {
                error = $"logical_address '{address}' is not a PLC tag address. Use a bit address such as %I1.5 or %M10.0, " +
                        "or a byte/word/dword/lword address such as %IB2, %QW64 or %MD100.";
                return null;
            }
            return normalized;
        }

        private static readonly Dictionary<string, char> TypeWidths = new Dictionary<string, char>(StringComparer.OrdinalIgnoreCase)
        {
            ["Bool"] = 'X',
            ["Byte"] = 'B', ["SInt"] = 'B', ["USInt"] = 'B', ["Char"] = 'B',
            ["Word"] = 'W', ["Int"] = 'W', ["UInt"] = 'W', ["WChar"] = 'W', ["Date"] = 'W', ["S5Time"] = 'W',
            ["DWord"] = 'D', ["DInt"] = 'D', ["UDInt"] = 'D', ["Real"] = 'D', ["Time"] = 'D', ["Time_Of_Day"] = 'D', ["TOD"] = 'D',
            ["LWord"] = 'L', ["LInt"] = 'L', ["ULInt"] = 'L', ["LReal"] = 'L', ["LTime"] = 'L', ["LTime_Of_Day"] = 'L', ["LTOD"] = 'L'
        };

        /// <summary>
        /// Checks that an elementary data type fits the address width (Bool: bit, Int: word, Real: dword, ...).
        /// Returns null when they fit or when the type is not an elementary type known here (TIA decides then).
        /// TIA Portal itself accepts e.g. a Bool at %MW210 and only reports it in the tag table, so this is checked first.
        /// </summary>
        public static string? CheckTypeFitsAddress(string? dataType, string? address)
        {
            if (dataType == null || address == null || !TypeWidths.TryGetValue(dataType.Trim('"'), out char width))
                return null;
            string body = address.TrimStart('%');
            if (body.Length < 2) return null;
            char actual = body.Contains(".") ? 'X' : char.ToUpperInvariant(body[1]);
            if (actual == width) return null;
            string Describe(char w) => w switch { 'X' => "a bit address such as %M10.0", 'B' => "a byte address such as %MB10", 'W' => "a word address such as %MW10", 'D' => "a dword address such as %MD10", _ => "an lword address such as %ML10" };
            return $"Data type {dataType} needs {Describe(width)}, but the address is {address}. Give data_type and logical_address together.";
        }

        /// <summary>True when another existing name equals newName ignoring case. currentName (the tag being renamed) is not a collision.</summary>
        public static bool HasNameCollision(IEnumerable<string> existingNames, string newName, string? currentName)
        {
            return existingNames.Any(name =>
                string.Equals(name, newName, StringComparison.OrdinalIgnoreCase) &&
                !(currentName != null && string.Equals(name, currentName, StringComparison.Ordinal)));
        }

        /// <summary>
        /// Delete and move decision: "proceed" or "refuse". References are listed as "used by" locations;
        /// referencesKnown is false when TIA's cross-reference service was not available for the tag.
        /// </summary>
        public static string DecideReferencedTag(int referenceCount, bool referencesKnown, string onReferenced)
        {
            if (string.Equals(onReferenced, "ignore", StringComparison.Ordinal))
                return "proceed";
            if (!referencesKnown || referenceCount > 0)
                return "refuse";
            return "proceed";
        }

        /// <summary>Returns the comment text of the preferred language: editing, then reference, then the first non-empty one.</summary>
        public static string PickComment(IReadOnlyDictionary<string, string> textsByCulture, string? editingCulture, string? referenceCulture)
        {
            foreach (string? culture in new[] { editingCulture, referenceCulture })
            {
                if (culture != null && textsByCulture.TryGetValue(culture, out string? text) && !string.IsNullOrEmpty(text))
                    return text;
            }
            return textsByCulture.Values.FirstOrDefault(text => !string.IsNullOrEmpty(text)) ?? "";
        }

        /// <summary>
        /// Checks one tag operation before TIA Portal is touched. Returns null when the operation is complete,
        /// otherwise the error. Normalizes action, logical address and on_referenced in place.
        /// </summary>
        public static string? ValidateOperation(PlcTagOperation operation, int index = -1)
        {
            string where = index < 0 ? "" : $"operations[{index}]: ";
            string action = (operation.Action ?? "").Trim().ToLowerInvariant();
            if (!Actions.Contains(action))
                return where + $"action must be one of {string.Join(", ", Actions)}.";
            operation.Action = action;

            string? nameError = CheckName(operation.TableName, "table_name") ?? CheckName(operation.TagName, "tag_name");
            if (nameError != null) return where + nameError;
            string? pathError = CheckGroupPath(operation.GroupPath, "group_path");
            if (pathError != null) return where + pathError;

            string onReferenced = (operation.OnReferenced ?? (action == "move" ? "ignore" : "fail")).Trim().ToLowerInvariant();
            if (!OnReferencedValues.Contains(onReferenced))
                return where + "on_referenced must be 'fail' or 'ignore'.";
            operation.OnReferenced = onReferenced;

            if (operation.LogicalAddress != null)
            {
                string? normalized = NormalizeLogicalAddress(operation.LogicalAddress, out string? addressError);
                if (normalized == null) return where + addressError;
                operation.LogicalAddress = normalized;
            }
            if (operation.DataType != null && (string.IsNullOrWhiteSpace(operation.DataType) ||
                                               !string.Equals(operation.DataType, operation.DataType.Trim(), StringComparison.Ordinal)))
                return where + "data_type must be a non-empty type name such as Bool, Int, Real or a PLC data type, without surrounding whitespace.";
            string? widthError = CheckTypeFitsAddress(operation.DataType, operation.LogicalAddress);
            if (widthError != null) return where + widthError;
            if (operation.Comments != null && operation.Comments.Keys.Any(string.IsNullOrWhiteSpace))
                return where + "comment language keys must be culture names such as 'fi-FI' or 'en-US'.";

            bool hasEdit = operation.NewName != null || operation.DataType != null || operation.LogicalAddress != null ||
                           operation.HasComment || operation.ExternalAccessible.HasValue ||
                           operation.ExternalVisible.HasValue || operation.ExternalWritable.HasValue;
            bool hasTarget = operation.TargetTableName != null || operation.TargetGroupPath != null;

            switch (action)
            {
                case "create":
                    if (operation.DataType == null)
                        return where + "create needs data_type.";
                    if (operation.LogicalAddress == null)
                        return where + "create needs logical_address; PLC tags always have an I, Q or M address.";
                    if (operation.NewName != null || hasTarget)
                        return where + "create takes no new_name, target_table_name or target_group_path.";
                    break;
                case "update":
                    if (!hasEdit)
                        return where + "update needs at least one of new_name, data_type, logical_address, comment, external_accessible, external_visible or external_writable.";
                    if (operation.NewName != null && CheckName(operation.NewName, "new_name") is string newNameError)
                        return where + newNameError;
                    if (hasTarget)
                        return where + "update does not move tags; use action 'move' with target_table_name.";
                    break;
                case "delete":
                    if (hasEdit || hasTarget)
                        return where + "delete takes only table_name, tag_name, group_path and on_referenced.";
                    break;
                case "move":
                    if (hasEdit)
                        return where + "move keeps every tag property; change them with a separate update.";
                    string? targetError = CheckName(operation.TargetTableName, "target_table_name") ??
                                          CheckGroupPath(operation.TargetGroupPath, "target_group_path");
                    if (targetError != null) return where + targetError;
                    break;
            }
            return null;
        }

        /// <summary>Validates every operation of a batch; returns the first error or null.</summary>
        public static string? ValidateBatch(IReadOnlyList<PlcTagOperation> operations, int maxOperations = 500, bool single = false)
        {
            if (operations == null || operations.Count == 0)
                return "operations must contain at least one operation.";
            if (operations.Count > maxOperations)
                return $"A batch is limited to {maxOperations} operations.";
            for (int i = 0; i < operations.Count; i++)
            {
                string? error = ValidateOperation(operations[i], single ? -1 : i);
                if (error != null) return error;
            }
            return null;
        }

        private static string? CheckName(string? name, string parameterName)
        {
            if (string.IsNullOrWhiteSpace(name) || !string.Equals(name, name!.Trim(), StringComparison.Ordinal) ||
                name.Any(c => char.IsControl(c)))
                return $"{parameterName} must be non-empty, without leading/trailing whitespace or control characters.";
            return null;
        }

        private static string? CheckGroupPath(string? path, string parameterName)
        {
            if (string.IsNullOrEmpty(path)) return null;
            if (!string.Equals(path, path!.Trim(), StringComparison.Ordinal) || path.StartsWith("/", StringComparison.Ordinal) ||
                path.EndsWith("/", StringComparison.Ordinal) || path.Contains("//"))
                return $"{parameterName} must be a relative slash-separated group path without empty segments; omit it or use \"\" for the root group.";
            return null;
        }
    }

    /// <summary>One PLC tag operation, as a single tool call or one entry of a batch.</summary>
    public class PlcTagOperation
    {
        public string Action { get; set; } = "";
        public string TableName { get; set; } = "";
        public string? GroupPath { get; set; }
        public string TagName { get; set; } = "";
        public string? NewName { get; set; }
        public string? DataType { get; set; }
        public string? LogicalAddress { get; set; }
        /// <summary>Comment in the project's editing language.</summary>
        public string? Comment { get; set; }
        /// <summary>Comments by culture name (e.g. fi-FI, en-US).</summary>
        public Dictionary<string, string>? Comments { get; set; }
        public bool? ExternalAccessible { get; set; }
        public bool? ExternalVisible { get; set; }
        public bool? ExternalWritable { get; set; }
        public string? TargetTableName { get; set; }
        public string? TargetGroupPath { get; set; }
        public string? OnReferenced { get; set; }

        public bool HasComment => Comment != null || (Comments != null && Comments.Count > 0);
    }
}

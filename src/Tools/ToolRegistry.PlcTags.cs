using System;
using System.Collections.Generic;
using System.Text.Json;
using TiaOpennessMcp.Protocol;
using TiaOpennessMcp.Tia;

namespace TiaOpennessMcp.Tools
{
    // Create, update (incl. rename), delete, move and batch changes of PLC tags.
    public partial class ToolRegistry
    {
        private const string TagTransactionNote =
            " Runs in one TIA Portal transaction: if anything fails nothing is changed. Every written value is read back.";

        private void RegisterPlcTagTools()
        {
            Register("tia_create_plc_tag",
                "Create one PLC tag in an exact tag table with data type, logical address, optional comment and HMI/OPC UA access flags. " +
                "Never overwrites: fails when any tag or constant in the PLC already has the name (case-insensitive). Warns when another tag uses the same address." +
                TagTransactionNote,
                schema =>
                {
                    AddTagLocationProperties(schema.Properties);
                    schema.Properties["tag_name"] = new ToolProperty { Type = "string", Description = "Name of the new tag." };
                    schema.Properties["data_type"] = new ToolProperty { Type = "string", Description = "Data type, e.g. Bool, Int, Word, Real or a PLC data type name." };
                    schema.Properties["logical_address"] = new ToolProperty { Type = "string", Description = "Address such as %I1.5, %Q0.0, %M10.0, %IW64 or %MD100; the '%' may be omitted." };
                    AddTagPropertyEditProperties(schema.Properties);
                    schema.Required = new List<string> { "table_name", "tag_name", "data_type", "logical_address" };
                },
                args => RunTagOperation("create_plc_tag", args, "create"));

            Register("tia_update_plc_tag",
                "Change one PLC tag in place: rename (new_name; blocks and HMI tags keep their references), data type, logical address, comment and " +
                "external_accessible/visible/writable. Only the given values change. A new name must not be used by any tag or constant in the PLC." +
                TagTransactionNote,
                schema =>
                {
                    AddTagLocationProperties(schema.Properties);
                    schema.Properties["tag_name"] = new ToolProperty { Type = "string", Description = "Exact (case-sensitive) current name of the tag." };
                    schema.Properties["new_name"] = new ToolProperty { Type = "string", Description = "New name; renames the tag in place." };
                    schema.Properties["data_type"] = new ToolProperty { Type = "string", Description = "New data type." };
                    schema.Properties["logical_address"] = new ToolProperty { Type = "string", Description = "New address such as %I1.5 or %QW64." };
                    AddTagPropertyEditProperties(schema.Properties);
                    schema.Required = new List<string> { "table_name", "tag_name" };
                },
                args => RunTagOperation("update_plc_tag", args, "update"));

            Register("tia_delete_plc_tag",
                "Delete one PLC tag by exact name from an exact tag table. Lists the tag's cross-references (blocks, HMI tags) first and by default " +
                "refuses to delete a tag that is used; to give a used tag a new name use tia_update_plc_tag instead, which keeps the references. " +
                "dry_run reports the tag and its references without deleting.",
                schema =>
                {
                    AddTagLocationProperties(schema.Properties);
                    schema.Properties["tag_name"] = new ToolProperty { Type = "string", Description = "Exact (case-sensitive) name of the tag." };
                    schema.Properties["on_referenced"] = OnReferencedProperty("delete", "fail");
                    schema.Properties["dry_run"] = new ToolProperty { Type = "boolean", Description = "Only report the tag and its references; delete nothing.", Default = false };
                    schema.Required = new List<string> { "table_name", "tag_name" };
                },
                args =>
                {
                    PlcTagOperation operation = ReadTagOperation(args, "delete");
                    var result = TiaManager.Instance.DeletePlcTagWithReferenceCheck(
                        GetStringProp(args, "plc_name"), operation, GetBoolProp(args, "dry_run", false));
                    return CallToolResult.Json(result, isError: !result.Success);
                });

            Register("tia_move_plc_tag",
                "Move one PLC tag to another tag table. Openness has no move, so the tag is deleted and created again in the target table with the same name, " +
                "data type, address, comments and access flags in one transaction; blocks that use it keep working (they find it by name). The tag's references are listed; " +
                "on_referenced 'fail' refuses to move a used tag." +
                TagTransactionNote + " dry_run checks the move in TIA Portal and rolls it back.",
                schema =>
                {
                    AddTagLocationProperties(schema.Properties);
                    schema.Properties["tag_name"] = new ToolProperty { Type = "string", Description = "Exact (case-sensitive) name of the tag." };
                    schema.Properties["target_table_name"] = new ToolProperty { Type = "string", Description = "Exact name of the tag table to move the tag to." };
                    schema.Properties["target_group_path"] = new ToolProperty { Type = "string", Description = "Exact tag-table-group path of the target table; omit or \"\" for the root group." };
                    schema.Properties["on_referenced"] = OnReferencedProperty("move", "ignore");
                    schema.Properties["dry_run"] = new ToolProperty { Type = "boolean", Description = "Check the move and roll it back.", Default = false };
                    schema.Required = new List<string> { "table_name", "tag_name", "target_table_name" };
                },
                args => RunTagOperation("move_plc_tag", args, "move"));

            Register("tia_apply_plc_tag_batch",
                "Apply several PLC tag changes (create, update, delete, move) in order in one TIA Portal transaction: all or nothing. Each operation takes the " +
                "same fields as the single-tag tool for its action; later operations see the effect of earlier ones. dry_run runs the whole batch and rolls it back.",
                schema =>
                {
                    schema.Properties["plc_name"] = new ToolProperty { Type = "string", Description = PlcSoftwareNameDescription };
                    var item = new Dictionary<string, ToolProperty>
                    {
                        ["action"] = new ToolProperty { Type = "string", Description = "create, update, delete or move.", Enum = new List<string>(PlcTagToolLogic.Actions) },
                        ["tag_name"] = new ToolProperty { Type = "string", Description = "Tag name (exact for update, delete and move)." },
                        ["new_name"] = new ToolProperty { Type = "string", Description = "update: new name." },
                        ["data_type"] = new ToolProperty { Type = "string", Description = "create (required) and update." },
                        ["logical_address"] = new ToolProperty { Type = "string", Description = "create (required) and update." },
                        ["target_table_name"] = new ToolProperty { Type = "string", Description = "move: target tag table." },
                        ["target_group_path"] = new ToolProperty { Type = "string", Description = "move: group path of the target table." },
                        ["on_referenced"] = new ToolProperty { Type = "string", Description = "delete: 'fail' (default) or 'ignore'; move: 'ignore' (default) or 'fail'.", Enum = new List<string>(PlcTagToolLogic.OnReferencedValues) }
                    };
                    AddTagLocationProperties(item, includePlc: false);
                    AddTagPropertyEditProperties(item);
                    schema.Properties["operations"] = new ToolProperty
                    {
                        Type = "array",
                        Description = "Operations in the order they are applied (at most 500).",
                        Items = new ToolProperty
                        {
                            Type = "object",
                            Properties = item,
                            Required = new List<string> { "action", "table_name", "tag_name" }
                        }
                    };
                    schema.Properties["dry_run"] = new ToolProperty { Type = "boolean", Description = "Run every operation in TIA Portal and roll the transaction back.", Default = false };
                    schema.Required = new List<string> { "operations" };
                },
                args =>
                {
                    var operations = new List<PlcTagOperation>();
                    if (!args.HasValue || !args.Value.TryGetProperty("operations", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
                        throw new ArgumentException("operations must be an array of tag operations.");
                    int index = 0;
                    foreach (JsonElement element in list.EnumerateArray())
                    {
                        if (element.ValueKind != JsonValueKind.Object)
                            throw new ArgumentException($"operations[{index}] must be an object.");
                        operations.Add(ReadTagOperation(element, GetStringProp(element, "action") ?? ""));
                        index++;
                    }
                    var result = TiaManager.Instance.ApplyPlcTagOperations(
                        "apply_plc_tag_batch", GetStringProp(args, "plc_name"), operations, GetBoolProp(args, "dry_run", false));
                    return CallToolResult.Json(result, isError: !result.Success);
                });
        }

        private CallToolResult RunTagOperation(string operationName, JsonElement? args, string action)
        {
            PlcTagOperation operation = ReadTagOperation(args, action);
            var result = TiaManager.Instance.ApplyPlcTagOperations(operationName, GetStringProp(args, "plc_name"),
                new List<PlcTagOperation> { operation }, GetBoolProp(args, "dry_run", false));
            return CallToolResult.Json(result, isError: !result.Success);
        }

        private static void AddTagLocationProperties(Dictionary<string, ToolProperty> properties, bool includePlc = true)
        {
            properties["table_name"] = new ToolProperty { Type = "string", Description = "Exact name of the tag table that holds the tag." };
            properties["group_path"] = new ToolProperty { Type = "string", Description = "Exact tag-table-group path of the table, e.g. 'IO/Inputs'; omit or \"\" for the root group." };
            if (includePlc)
                properties["plc_name"] = new ToolProperty { Type = "string", Description = PlcSoftwareNameDescription };
        }

        private static void AddTagPropertyEditProperties(Dictionary<string, ToolProperty> properties)
        {
            properties["comment"] = new ToolProperty
            {
                Type = null,
                Description = "Comment: a string for the project's editing language, or an object of culture name to text, e.g. {\"de-DE\":\"Motorschutz\",\"en-US\":\"Motor protection\"}.",
                AnyOf = new List<ToolProperty>
                {
                    new ToolProperty { Type = "string" },
                    new ToolProperty { Type = "object", AdditionalProperties = new ToolProperty { Type = "string" } }
                }
            };
            properties["external_accessible"] = new ToolProperty { Type = "boolean", Description = "Accessible from HMI/OPC UA/Web API." };
            properties["external_visible"] = new ToolProperty { Type = "boolean", Description = "Visible in HMI engineering." };
            properties["external_writable"] = new ToolProperty { Type = "boolean", Description = "Writable from HMI/OPC UA/Web API." };
        }

        private static ToolProperty OnReferencedProperty(string verb, string defaultValue) => new ToolProperty
        {
            Type = "string",
            Description = $"What to do when the tag is used (has cross-references) or its use cannot be read: 'fail' refuses, 'ignore' does the {verb} anyway. Default '{defaultValue}'.",
            Enum = new List<string>(PlcTagToolLogic.OnReferencedValues),
            Default = defaultValue
        };

        private static PlcTagOperation ReadTagOperation(JsonElement? element, string action)
        {
            var operation = new PlcTagOperation
            {
                Action = action,
                TableName = GetStringProp(element, "table_name") ?? "",
                GroupPath = GetStringProp(element, "group_path"),
                TagName = GetStringProp(element, "tag_name") ?? "",
                NewName = GetStringProp(element, "new_name"),
                DataType = GetStringProp(element, "data_type"),
                LogicalAddress = GetStringProp(element, "logical_address"),
                ExternalAccessible = GetNullableBoolProp(element, "external_accessible"),
                ExternalVisible = GetNullableBoolProp(element, "external_visible"),
                ExternalWritable = GetNullableBoolProp(element, "external_writable"),
                TargetTableName = GetStringProp(element, "target_table_name"),
                TargetGroupPath = GetStringProp(element, "target_group_path"),
                OnReferenced = GetStringProp(element, "on_referenced")
            };
            if (element.HasValue && element.Value.TryGetProperty("comment", out JsonElement comment))
            {
                if (comment.ValueKind == JsonValueKind.String)
                    operation.Comment = comment.GetString();
                else if (comment.ValueKind == JsonValueKind.Object)
                {
                    operation.Comments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (JsonProperty language in comment.EnumerateObject())
                    {
                        if (language.Value.ValueKind != JsonValueKind.String)
                            throw new ArgumentException($"comment.{language.Name} must be a string.");
                        operation.Comments[language.Name] = language.Value.GetString() ?? "";
                    }
                }
                else if (comment.ValueKind != JsonValueKind.Null)
                    throw new ArgumentException("comment must be a string or an object of culture name to text.");
            }
            return operation;
        }
    }
}

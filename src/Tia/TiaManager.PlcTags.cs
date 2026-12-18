using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Siemens.Engineering;
using Siemens.Engineering.CrossReference;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Tags;

namespace TiaOpennessMcp.Tia
{
    // Create, update (incl. in-place rename), delete and move of PLC tags, single or as a batch.
    // Every call runs in one Openness transaction: when any operation fails, or for a dry run, nothing is committed
    // and TIA Portal rolls the project back. Tag names are unique in the PLC (tags and constants of every table),
    // so name checks look at all tag tables. Delete and move list the tag's "used by" cross-references first.
    public partial class TiaManager
    {
        private const string TagTransactionText = "PLC tag changes (MCP)";

        public PlcTagToolResult ApplyPlcTagOperations(string operationName, string? plcName, List<PlcTagOperation> operations, bool dryRun)
        {
            var result = new PlcTagToolResult { Operation = operationName, DryRun = dryRun };
            string? inputError = PlcTagToolLogic.ValidateBatch(operations, single: operationName != "apply_plc_tag_batch");
            if (inputError != null)
                return result.Fail("invalid_input", inputError, plcName);

            PlcSoftware plc;
            try
            {
                plc = ResolveMutationPlc(plcName);
            }
            catch (PlcMutationRejectedException ex)
            {
                return result.Fail(ex.Status, ex.Message, plcName);
            }
            result.PlcName = plc.Name;
            Dictionary<string, string> initialState = ReadTagState(plc);

            bool failed = false;
            try
            {
                using (ExclusiveAccess access = _tiaPortal!.ExclusiveAccess(TagTransactionText))
                using (Transaction transaction = access.Transaction(_project!, TagTransactionText))
                {
                    for (int i = 0; i < operations.Count; i++)
                    {
                        var outcome = new PlcTagOperationOutcome
                        {
                            Index = i,
                            Action = operations[i].Action,
                            TagName = operations[i].TagName,
                            TablePath = BuildResultPath(operations[i].GroupPath, operations[i].TableName)
                        };
                        result.Operations.Add(outcome);
                        try
                        {
                            ApplyPlcTagOperation(plc, operations[i], outcome, dryRun);
                        }
                        catch (PlcMutationRejectedException ex)
                        {
                            outcome.Status = ex.Status;
                            outcome.Message = ex.Message;
                        }
                        catch (Exception ex) when (ex is EngineeringException || ex is COMException)
                        {
                            outcome.Status = "api_failure";
                            outcome.Message = $"TIA Portal rejected the change: {ex.Message}";
                        }

                        if (outcome.Status != "ok" && outcome.Status != "planned")
                        {
                            failed = true;
                            break;
                        }
                    }

                    if (!failed && !dryRun)
                        transaction.CommitOnDispose();
                }
            }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException || ex is InvalidOperationException)
            {
                // The transaction itself (start, commit or rollback) failed.
                result.Success = false;
                result.Status = "api_failure";
                result.Committed = false;
                result.Message = $"The tag transaction failed: {ex.Message}. Read the tags back before retrying.";
                result.Warnings.Add("The project state is unknown; check the tags with tia_get_tags.");
                return result;
            }

            result.Committed = !failed && !dryRun;
            VerifyAfterTransaction(plc, initialState, result);

            if (failed)
            {
                var failure = result.Operations.Last();
                result.Success = false;
                result.Status = failure.Status;
                result.Message = (operations.Count > 1 ? $"Operation {failure.Index} ({failure.Action} '{failure.TagName}') failed: " : "") +
                                 failure.Message + " Nothing was changed; the transaction was rolled back.";
                foreach (var skipped in operations.Skip(result.Operations.Count).Select((op, k) => (op, k)))
                    result.Operations.Add(new PlcTagOperationOutcome
                    {
                        Index = result.Operations.Count,
                        Action = skipped.op.Action,
                        TagName = skipped.op.TagName,
                        TablePath = BuildResultPath(skipped.op.GroupPath, skipped.op.TableName),
                        Status = "not_run"
                    });
            }
            else
            {
                result.Success = result.Warnings.All(w => !w.StartsWith("Verification", StringComparison.Ordinal));
                result.Status = !result.Success ? "verification_failed" : dryRun ? "dry_run" : "applied";
                result.Message = dryRun
                    ? "Dry run: every operation was checked by TIA Portal inside a transaction that was rolled back. Nothing was changed."
                    : $"{operations.Count} operation(s) applied in one transaction and read back.";
            }
            return result;
        }

        public PlcTagToolResult DeletePlcTagWithReferenceCheck(string? plcName, PlcTagOperation operation, bool dryRun)
        {
            // A dry-run delete only reports the tag and its references; nothing is deleted or rolled back.
            if (!dryRun)
                return ApplyPlcTagOperations("delete_plc_tag", plcName, new List<PlcTagOperation> { operation }, false);

            var result = new PlcTagToolResult { Operation = "delete_plc_tag", DryRun = true };
            string? inputError = PlcTagToolLogic.ValidateOperation(operation);
            if (inputError != null)
                return result.Fail("invalid_input", inputError, plcName);
            try
            {
                var plc = ResolveMutationPlc(plcName);
                result.PlcName = plc.Name;
                var outcome = new PlcTagOperationOutcome
                {
                    Action = "delete",
                    TagName = operation.TagName,
                    TablePath = BuildResultPath(operation.GroupPath, operation.TableName)
                };
                result.Operations.Add(outcome);
                ApplyPlcTagOperation(plc, operation, outcome, dryRun: true);
                result.Success = outcome.Status == "planned";
                result.Status = result.Success ? "dry_run" : outcome.Status;
                result.Message = result.Success
                    ? "Dry run: the tag would be deleted. Nothing was changed."
                    : outcome.Message;
                return result;
            }
            catch (PlcMutationRejectedException ex)
            {
                if (result.Operations.Count == 1) { result.Operations[0].Status = ex.Status; result.Operations[0].Message = ex.Message; }
                return result.Fail(ex.Status, ex.Message, result.PlcName.Length > 0 ? result.PlcName : plcName);
            }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException)
            {
                return result.Fail("api_failure", ex.Message, result.PlcName.Length > 0 ? result.PlcName : plcName);
            }
        }

        private void ApplyPlcTagOperation(PlcSoftware plc, PlcTagOperation op, PlcTagOperationOutcome outcome, bool dryRun)
        {
            PlcTagTable table = ResolveTagTable(plc.TagTableGroup, op.TableName, op.GroupPath);
            string groupPath = NormalizePlcMutationGroupPath(op.GroupPath);
            outcome.TablePath = AppendPath(groupPath, table.Name);

            if (op.Action == "create")
            {
                if (PlcTagToolLogic.HasNameCollision(CollectPlcTagNamespace(plc.TagTableGroup), op.TagName, null))
                    throw new PlcMutationRejectedException("collision",
                        $"A PLC tag or constant named '{op.TagName}' already exists in PLC '{plc.Name}' (names are compared case-insensitively). Existing tags are never overwritten.");
                AddSameAddressWarning(plc, op.LogicalAddress!, op.TagName, outcome);

                PlcTag created = table.Tags.Create(op.TagName, op.DataType!, op.LogicalAddress!);
                ApplyTagProperties(created, op);
                outcome.After = VerifyTag(table, op.TagName, groupPath, op, outcome);
                outcome.Status = "ok";
                outcome.Message = "Tag created.";
                return;
            }

            PlcTag target = FindTagInTable(table, op.TagName, outcome.TablePath);
            outcome.Before = ReadPlcTagSnapshot(target, table.Name, groupPath);

            switch (op.Action)
            {
                case "update":
                {
                    string finalName = op.NewName ?? target.Name;
                    if (op.NewName != null && !string.Equals(op.NewName, target.Name, StringComparison.Ordinal))
                    {
                        if (PlcTagToolLogic.HasNameCollision(CollectPlcTagNamespace(plc.TagTableGroup), op.NewName, target.Name))
                            throw new PlcMutationRejectedException("collision",
                                $"A PLC tag or constant named '{op.NewName}' already exists in PLC '{plc.Name}' (names are compared case-insensitively).");
                        target.Name = op.NewName;
                    }
                    if ((op.DataType == null) != (op.LogicalAddress == null) &&
                        PlcTagToolLogic.CheckTypeFitsAddress(op.DataType ?? outcome.Before.DataType,
                            op.LogicalAddress ?? outcome.Before.LogicalAddress) is string widthError)
                        throw new PlcMutationRejectedException("invalid_input", widthError);
                    if (op.LogicalAddress != null &&
                        !string.Equals(op.LogicalAddress, outcome.Before.LogicalAddress, StringComparison.OrdinalIgnoreCase))
                        AddSameAddressWarning(plc, op.LogicalAddress, finalName, outcome);
                    SetTypeAndAddress(target, op.DataType, op.LogicalAddress);
                    ApplyTagProperties(target, op);
                    outcome.After = VerifyTag(table, finalName, groupPath, op, outcome);
                    outcome.Status = "ok";
                    outcome.Message = op.NewName != null && op.NewName != op.TagName
                        ? "Tag updated; renamed in place, so blocks and HMI tags keep their references (blocks that use it are recompiled by the next tia_compile)."
                        : "Tag updated.";
                    return;
                }
                case "delete":
                {
                    CheckReferences(target, op, outcome, "delete");
                    if (dryRun)
                    {
                        outcome.Status = "planned";
                        outcome.Message = "The tag would be deleted.";
                        return;
                    }
                    target.Delete();
                    if (table.Tags.Find(op.TagName) != null)
                        throw new PlcMutationRejectedException("verification_failed", "Delete() returned but the tag is still in the table.");
                    outcome.Status = "ok";
                    outcome.Message = outcome.References.Count > 0
                        ? "Tag deleted. The blocks that used it (see references) no longer compile (\"Tag not defined\") until they are changed."
                        : "Tag deleted.";
                    return;
                }
                case "move":
                {
                    PlcTagTable destination = ResolveTagTable(plc.TagTableGroup, op.TargetTableName!, op.TargetGroupPath);
                    string destinationPath = NormalizePlcMutationGroupPath(op.TargetGroupPath);
                    outcome.TargetTablePath = AppendPath(destinationPath, destination.Name);
                    if (ReferenceEquals(destination, table) || destination.Equals(table))
                        throw new PlcMutationRejectedException("invalid_input", "The tag is already in the target tag table.");
                    CheckReferences(target, op, outcome, "move");

                    // Openness has no move: the tag is deleted and created again in the target table with the same
                    // name, data type, address, comments and HMI/OPC UA access flags.
                    PlcTagSnapshot before = outcome.Before;
                    var recreate = new PlcTagOperation
                    {
                        Action = "create",
                        TagName = before.Name,
                        DataType = before.DataType,
                        LogicalAddress = before.LogicalAddress,
                        Comments = before.Comments.Count > 0 ? new Dictionary<string, string>(before.Comments) : null,
                        ExternalAccessible = before.ExternalAccessible,
                        ExternalVisible = before.ExternalVisible,
                        ExternalWritable = before.ExternalWritable
                    };
                    target.Delete();
                    PlcTag moved = destination.Tags.Create(before.Name, before.DataType, before.LogicalAddress);
                    ApplyTagProperties(moved, recreate);
                    outcome.After = VerifyTag(destination, before.Name, destinationPath, recreate, outcome);
                    if (table.Tags.Find(before.Name) != null)
                        throw new PlcMutationRejectedException("verification_failed", "The tag is still in the source table after the move.");
                    outcome.Status = "ok";
                    outcome.Message = "Tag moved (deleted and created again with the same properties).";
                    if (outcome.References.Count > 0)
                        outcome.Warnings.Add("The tag is used (see references); the users find it again by name. Run tia_compile to confirm.");
                    return;
                }
            }
        }

        // Comments and access flags; name, data type and address are set by the caller.
        private void ApplyTagProperties(PlcTag tag, PlcTagOperation op)
        {
            if (op.Comment != null || op.Comments != null)
                SetComments(tag.Comment, op.Comment, op.Comments);
            if (op.ExternalAccessible.HasValue) tag.ExternalAccessible = op.ExternalAccessible.Value;
            if (op.ExternalVisible.HasValue) tag.ExternalVisible = op.ExternalVisible.Value;
            if (op.ExternalWritable.HasValue) tag.ExternalWritable = op.ExternalWritable.Value;
        }

        private static void SetTypeAndAddress(PlcTag tag, string? dataType, string? address)
        {
            if (dataType == null && address == null) return;
            if (dataType != null && address != null)
            {
                // Some changes need the address first (Bool %I1.5 -> Int %IW2), others the type first.
                try
                {
                    tag.DataTypeName = dataType;
                    tag.LogicalAddress = address;
                }
                catch (Exception first) when (first is EngineeringException || first is COMException)
                {
                    try
                    {
                        tag.LogicalAddress = address;
                        tag.DataTypeName = dataType;
                    }
                    catch (Exception second) when (second is EngineeringException || second is COMException)
                    {
                        throw new PlcMutationRejectedException("api_failure",
                            $"TIA Portal rejected data type '{dataType}' with address '{address}': {first.Message}");
                    }
                }
                return;
            }
            if (dataType != null) tag.DataTypeName = dataType;
            if (address != null) tag.LogicalAddress = address;
        }

        private void SetComments(MultilingualText text, string? editingLanguageComment, Dictionary<string, string>? comments)
        {
            var settings = _project!.LanguageSettings;
            if (editingLanguageComment != null)
            {
                Language editing = settings.EditingLanguage;
                MultilingualTextItem? item = text.Items.Find(editing);
                if (item == null)
                    throw new PlcMutationRejectedException("invalid_input",
                        $"The editing language '{editing.Culture.Name}' has no comment entry on this tag.");
                item.Text = editingLanguageComment;
            }
            if (comments == null) return;
            foreach (var pair in comments)
            {
                Language? language = settings.Languages.FirstOrDefault(candidate =>
                    string.Equals(candidate.Culture.Name, pair.Key.Trim(), StringComparison.OrdinalIgnoreCase));
                MultilingualTextItem? item = language == null ? null : text.Items.Find(language);
                if (item == null)
                {
                    string active = string.Join(", ", text.Items.Select(i => i.Language.Culture.Name));
                    throw new PlcMutationRejectedException("invalid_input",
                        $"Comment language '{pair.Key}' is not an active project language. Active languages: {active}.");
                }
                item.Text = pair.Value ?? "";
            }
        }

        private PlcTagSnapshot VerifyTag(PlcTagTable table, string name, string groupPath, PlcTagOperation op, PlcTagOperationOutcome outcome)
        {
            PlcTag? tag = table.Tags.Find(name);
            if (tag == null || !string.Equals(tag.Name, name, StringComparison.Ordinal))
                throw new PlcMutationRejectedException("verification_failed", $"Tag '{name}' was not found in table '{table.Name}' on read-back.");
            PlcTagSnapshot snapshot = ReadPlcTagSnapshot(tag, table.Name, groupPath);

            var mismatches = new List<string>();
            if (op.DataType != null && !string.Equals(snapshot.DataType, op.DataType, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(snapshot.DataType.Trim('"'), op.DataType.Trim('"'), StringComparison.OrdinalIgnoreCase))
                mismatches.Add($"data type is '{snapshot.DataType}', not '{op.DataType}'");
            if (op.LogicalAddress != null && !string.Equals(snapshot.LogicalAddress, op.LogicalAddress, StringComparison.OrdinalIgnoreCase))
                mismatches.Add($"address is '{snapshot.LogicalAddress}', not '{op.LogicalAddress}'");
            if (op.Comment != null && !string.Equals(snapshot.Comment, op.Comment, StringComparison.Ordinal) &&
                !string.Equals(ReadCommentFor(tag, _project!.LanguageSettings.EditingLanguage), op.Comment, StringComparison.Ordinal))
                mismatches.Add("the editing-language comment differs");
            if (op.Comments != null)
                foreach (var pair in op.Comments)
                {
                    snapshot.Comments.TryGetValue(FindCultureKey(snapshot.Comments, pair.Key) ?? pair.Key, out string? actual);
                    if (!string.Equals(actual ?? "", pair.Value ?? "", StringComparison.Ordinal))
                        mismatches.Add($"comment '{pair.Key}' differs");
                }
            if (op.ExternalAccessible.HasValue && snapshot.ExternalAccessible != op.ExternalAccessible)
                mismatches.Add($"external_accessible is {snapshot.ExternalAccessible}");
            if (op.ExternalVisible.HasValue && snapshot.ExternalVisible != op.ExternalVisible)
                mismatches.Add($"external_visible is {snapshot.ExternalVisible}");
            if (op.ExternalWritable.HasValue && snapshot.ExternalWritable != op.ExternalWritable)
                mismatches.Add($"external_writable is {snapshot.ExternalWritable}");
            if (mismatches.Count > 0)
                throw new PlcMutationRejectedException("verification_failed",
                    $"Read-back of '{name}' does not match the request: {string.Join("; ", mismatches)}. TIA Portal may have adjusted a dependent value.");
            return snapshot;
        }

        private static string? FindCultureKey(Dictionary<string, string> texts, string culture) =>
            texts.Keys.FirstOrDefault(key => string.Equals(key, culture, StringComparison.OrdinalIgnoreCase));

        private static string ReadCommentFor(PlcTag tag, Language language)
        {
            try { return tag.Comment.Items.Find(language)?.Text ?? ""; }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException) { return ""; }
        }

        private void CheckReferences(PlcTag tag, PlcTagOperation op, PlcTagOperationOutcome outcome, string verb)
        {
            outcome.References = ReadTagReferences(tag, out bool known);
            outcome.ReferencesKnown = known;
            if (PlcTagToolLogic.DecideReferencedTag(outcome.References.Count, known, op.OnReferenced ?? "fail") == "refuse")
            {
                throw new PlcMutationRejectedException(known ? "referenced" : "references_unknown", known
                    ? $"Tag '{tag.Name}' is used in {outcome.References.Count} place(s) (see references); not going to {verb} it. " +
                      "Pass on_referenced 'ignore' to " + verb + " it anyway" +
                      (verb == "delete" ? ", or rename it with tia_update_plc_tag (rename keeps the references)." : ".")
                    : $"TIA Portal's cross-reference service is not available for tag '{tag.Name}', so its use is unknown; pass on_referenced 'ignore' to {verb} it anyway.");
            }
        }

        private static List<PlcTagReference> ReadTagReferences(PlcTag tag, out bool known)
        {
            var references = new List<PlcTagReference>();
            CrossReferenceService? service = tag.GetService<CrossReferenceService>();
            known = service != null;
            if (service == null) return references;

            CrossReferenceResult crossReferences = service.GetCrossReferences(CrossReferenceFilter.ObjectsWithReferences);
            void Walk(SourceObject source)
            {
                foreach (ReferenceObject reference in source.References)
                {
                    foreach (Location location in reference.Locations)
                    {
                        if (location.ReferenceType != ReferenceType.UsedBy) continue;
                        references.Add(new PlcTagReference
                        {
                            Object = string.IsNullOrEmpty(reference.Path) ? reference.Name : reference.Path,
                            ObjectType = reference.TypeName ?? "",
                            Location = location.ReferenceLocation ?? location.Name ?? "",
                            Access = location.Access.ToString()
                        });
                    }
                }
                foreach (SourceObject child in source.Children) Walk(child);
            }
            foreach (SourceObject source in crossReferences.Sources) Walk(source);
            return references;
        }

        private void AddSameAddressWarning(PlcSoftware plc, string address, string tagName, PlcTagOperationOutcome outcome)
        {
            var sameAddress = EnumeratePlcTags(plc.TagTableGroup, "")
                .Where(entry => !string.Equals(entry.Tag.Name, tagName, StringComparison.Ordinal) &&
                                string.Equals(entry.Tag.LogicalAddress, address, StringComparison.OrdinalIgnoreCase))
                .Select(entry => $"'{entry.Tag.Name}' ({AppendPath(entry.GroupPath, entry.Table.Name)})")
                .ToList();
            if (sameAddress.Count > 0)
                outcome.Warnings.Add($"Address {address} is also used by {string.Join(", ", sameAddress)}.");
        }

        private static PlcTag FindTagInTable(PlcTagTable table, string tagName, string tablePath)
        {
            PlcTag? tag = table.Tags.Find(tagName);
            if (tag != null && string.Equals(tag.Name, tagName, StringComparison.Ordinal))
                return tag;
            var caseOnly = table.Tags.Cast<PlcTag>()
                .FirstOrDefault(candidate => string.Equals(candidate.Name, tagName, StringComparison.OrdinalIgnoreCase));
            throw new PlcMutationRejectedException("not_found",
                $"Tag '{tagName}' was not found in tag table '{tablePath}'." +
                (caseOnly != null ? $" Names are matched exactly; did you mean '{caseOnly.Name}'?" : ""));
        }

        private static IEnumerable<string> CollectPlcTagNamespace(PlcTagTableGroup root)
        {
            foreach (var (table, _) in EnumeratePlcTagTables(root, ""))
            {
                foreach (PlcTag tag in table.Tags) yield return tag.Name;
                foreach (PlcUserConstant constant in table.UserConstants) yield return constant.Name;
                foreach (PlcSystemConstant constant in table.SystemConstants) yield return constant.Name;
            }
        }

        private static IEnumerable<(PlcTagTable Table, string GroupPath)> EnumeratePlcTagTables(PlcTagTableGroup group, string path)
        {
            foreach (PlcTagTable table in group.TagTables) yield return (table, path);
            foreach (PlcTagTableUserGroup sub in group.Groups)
                foreach (var entry in EnumeratePlcTagTables(sub, string.IsNullOrEmpty(path) ? sub.Name : $"{path}/{sub.Name}"))
                    yield return entry;
        }

        private static IEnumerable<(PlcTag Tag, PlcTagTable Table, string GroupPath)> EnumeratePlcTags(PlcTagTableGroup root, string path)
        {
            foreach (var (table, groupPath) in EnumeratePlcTagTables(root, path))
                foreach (PlcTag tag in table.Tags) yield return (tag, table, groupPath);
        }

        // Name -> "group/table|type|address" of every tag in the PLC.
        private static Dictionary<string, string> ReadTagState(PlcSoftware plc)
        {
            var state = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (tag, table, groupPath) in EnumeratePlcTags(plc.TagTableGroup, ""))
                state[tag.Name] = AppendPath(groupPath, table.Name) + "|" + tag.DataTypeName + "|" + tag.LogicalAddress;
            return state;
        }

        private void VerifyAfterTransaction(PlcSoftware plc, Dictionary<string, string> initialState, PlcTagToolResult result)
        {
            // After commit: the final state must still be there. After rollback: every touched name must be as before.
            try
            {
                Dictionary<string, string> current = ReadTagState(plc);
                if (result.Committed)
                {
                    foreach (var outcome in result.Operations)
                    {
                        if (outcome.After != null &&
                            (!current.TryGetValue(outcome.After.Name, out string? found) ||
                             !found.StartsWith(AppendPath(outcome.After.GroupPath, outcome.After.TableName) + "|", StringComparison.Ordinal)))
                            result.Warnings.Add($"Verification after commit: tag '{outcome.After.Name}' is not where it was written.");
                        if (outcome.Action == "delete" && outcome.Status == "ok" && current.ContainsKey(outcome.TagName))
                            result.Warnings.Add($"Verification after commit: deleted tag '{outcome.TagName}' still exists.");
                    }
                    return;
                }

                var touched = new HashSet<string>(StringComparer.Ordinal);
                foreach (var outcome in result.Operations)
                {
                    touched.Add(outcome.TagName);
                    if (outcome.Before != null) touched.Add(outcome.Before.Name);
                    if (outcome.After != null) touched.Add(outcome.After.Name);
                }
                foreach (string name in touched)
                {
                    initialState.TryGetValue(name, out string? before);
                    current.TryGetValue(name, out string? now);
                    if (!string.Equals(before, now, StringComparison.Ordinal))
                        result.Warnings.Add($"Verification after rollback: tag '{name}' is not back as it was " +
                                            $"(before: {before ?? "absent"}, now: {now ?? "absent"}); check it in TIA Portal.");
                }
            }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException)
            {
                result.Warnings.Add($"Verification read-back failed: {ex.Message}");
            }
        }

        internal PlcTagSnapshot ReadPlcTagSnapshot(PlcTag tag, string tableName, string groupPath)
        {
            Dictionary<string, string> comments = ReadMultilingualTexts(tag.Comment);
            return new PlcTagSnapshot
            {
                Name = tag.Name,
                DataType = tag.DataTypeName,
                LogicalAddress = tag.LogicalAddress,
                Comment = PickProjectComment(comments),
                Comments = comments,
                ExternalAccessible = tag.ExternalAccessible,
                ExternalVisible = tag.ExternalVisible,
                ExternalWritable = tag.ExternalWritable,
                TableName = tableName,
                GroupPath = groupPath
            };
        }

        /// <summary>Non-empty texts of a multilingual text by culture name (fi-FI, en-US, ...).</summary>
        private static Dictionary<string, string> ReadMultilingualTexts(MultilingualText? text)
        {
            var texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (text == null) return texts;
            try
            {
                foreach (MultilingualTextItem item in text.Items)
                {
                    string value = item.Text ?? "";
                    if (value.Length > 0) texts[item.Language.Culture.Name] = value;
                }
            }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException) { }
            return texts;
        }

        /// <summary>The comment in the project's editing language, else its reference language, else the first non-empty one.</summary>
        private string PickProjectComment(Dictionary<string, string> texts)
        {
            if (texts.Count == 0) return "";
            string? editing = null, reference = null;
            try
            {
                editing = _project?.LanguageSettings.EditingLanguage?.Culture.Name;
                reference = _project?.LanguageSettings.ReferenceLanguage?.Culture.Name;
            }
            catch (Exception ex) when (ex is EngineeringException || ex is COMException) { }
            return PlcTagToolLogic.PickComment(texts, editing, reference);
        }

        private string ReadPlcTagComment(PlcTag tag) => PickProjectComment(ReadMultilingualTexts(tag.Comment));
    }

    public class PlcTagSnapshot
    {
        public string Name { get; set; } = "";
        public string DataType { get; set; } = "";
        public string LogicalAddress { get; set; } = "";
        public string Comment { get; set; } = "";
        public Dictionary<string, string> Comments { get; set; } = new Dictionary<string, string>();
        public bool ExternalAccessible { get; set; }
        public bool ExternalVisible { get; set; }
        public bool ExternalWritable { get; set; }
        public string TableName { get; set; } = "";
        public string GroupPath { get; set; } = "";
    }

    public class PlcTagReference
    {
        public string Object { get; set; } = "";
        public string ObjectType { get; set; } = "";
        public string Location { get; set; } = "";
        public string Access { get; set; } = "";
    }

    public class PlcTagOperationOutcome
    {
        public int Index { get; set; }
        public string Action { get; set; } = "";
        public string Status { get; set; } = "";
        public string TagName { get; set; } = "";
        public string TablePath { get; set; } = "";
        public string? TargetTablePath { get; set; }
        public string Message { get; set; } = "";
        public PlcTagSnapshot? Before { get; set; }
        public PlcTagSnapshot? After { get; set; }
        public bool? ReferencesKnown { get; set; }
        public List<PlcTagReference> References { get; set; } = new List<PlcTagReference>();
        public List<string> Warnings { get; set; } = new List<string>();
    }

    public class PlcTagToolResult
    {
        public bool Success { get; set; }
        public string Operation { get; set; } = "";
        public string Status { get; set; } = "";
        public string PlcName { get; set; } = "";
        public bool DryRun { get; set; }
        public bool Committed { get; set; }
        public string Message { get; set; } = "";
        public List<PlcTagOperationOutcome> Operations { get; set; } = new List<PlcTagOperationOutcome>();
        public List<string> Warnings { get; set; } = new List<string>();

        public PlcTagToolResult Fail(string status, string message, string? plcName)
        {
            Success = false;
            Status = status;
            Message = message;
            PlcName = plcName ?? PlcName;
            return this;
        }
    }
}

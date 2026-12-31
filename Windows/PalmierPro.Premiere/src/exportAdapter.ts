type Premiere = import("@adobe/premierepro").premierepro;
type Project = import("@adobe/premierepro").Project;
type Sequence = import("@adobe/premierepro").Sequence;
type Json = Record<string, unknown>;
type Result = { success: boolean; summary: string; errorCode: string | null; data: Json; changed: boolean };
export async function handleExportTool(ppro: Premiere, tool: string, args: Record<string, unknown>): Promise<Result | undefined> {
  if (tool !== "export_project") return undefined;
  try {
    const project = await ppro.Project.getActiveProject();
    if (!project) return failure("No active Premiere project.", "no_active_project");
    return await exportProject(ppro, project, args);
  } catch (error) {
    return failure(error instanceof Error ? error.message : String(error), "invalid_or_rejected_request");
  }
}

async function exportProject(ppro: Premiere, project: Project, args: Json): Promise<Result> {
  const mode = args.mode === undefined ? "video" : string(args.mode, "mode");
  if (typeof args.outputPath !== "string") return failure("outputPath is required for Premiere exports; this adapter does not choose a destination.", "invalid_arguments");
  const outputPath = absoluteWindowsPath(args.outputPath, "outputPath");
  if (typeof args.overwrite !== "undefined" && typeof args.overwrite !== "boolean") throw new Error("overwrite must be a boolean.");
  const sequence = await resolveSequence(project, args.timelineId);

  if (mode === "palmier" || mode === "xml") return failure(`The pinned Premiere SDK does not expose the upstream ${mode} export format.`, "capability_unavailable");
  if (mode === "fcpxml") {
    if (args.codec !== undefined || args.resolution !== undefined || args.presetPath !== undefined) return failure("codec, resolution, and presetPath do not apply to FCPXML exports.", "invalid_arguments");
    if (args.fcpxmlTarget !== undefined && args.fcpxmlTarget !== "resolve") return failure("Premiere's FCPXML converter has no target-specific mode; fcpxmlTarget='fcp' is unsupported.", "capability_unavailable");
    if (!outputPath.toLocaleLowerCase().endsWith(".fcpxml")) return failure("FCPXML outputPath must end in .fcpxml.", "invalid_arguments");
    const ok = await ppro.ProjectConverter.exportAsFinalCutProXML(sequence, outputPath, true);
    if (!ok) return failure("Premiere's FCPXML converter reported failure.", "export_failed");
    return { success: true, summary: "Premiere completed the FCPXML conversion.", errorCode: null, data: { status: "completed", mode: "fcpxml", path: outputPath, timeline: sequence.name, note: "Completion is based on the converter's successful return." }, changed: false };
  }
  if (mode !== "video") return failure("mode must be video, fcpxml, xml, or palmier.", "invalid_arguments");
  if (args.codec !== undefined || args.resolution !== undefined) return failure("Codec and resolution semantics require a verified preset mapping, which this adapter does not have. Supply presetPath and omit codec/resolution.", "capability_unavailable");
  if (typeof args.presetPath !== "string") return failure("Video export requires an explicit presetPath (.epr) and exact outputPath.", "invalid_arguments");
  const presetPath = absoluteWindowsPath(args.presetPath, "presetPath");
  if (!presetPath.toLocaleLowerCase().endsWith(".epr")) return failure("presetPath must point to an Adobe .epr export preset.", "invalid_arguments");
  const manager = ppro.EncoderManager.getManager();
  if (!manager.isAMEInstalled) return failure("Adobe Media Encoder is not installed; Premiere did not queue the export.", "ame_unavailable");
  const extension = (await ppro.EncoderManager.getExportFileExtension(sequence, presetPath)).replace(/^\./, "").toLocaleLowerCase();
  if (!extension || !outputPath.toLocaleLowerCase().endsWith(`.${extension}`)) return failure(`outputPath must use the preset's .${extension || "<unknown>"} extension.`, "invalid_arguments");
  if (!await manager.launchEncoder()) return failure("Premiere could not launch Adobe Media Encoder; export was not queued.", "ame_unavailable");
  const queued = await manager.exportSequence(sequence, ppro.Constants.ExportType.QUEUE_TO_AME, outputPath, presetPath, true);
  if (!queued) return failure("Premiere rejected the export queue request.", "export_rejected");
  return { success: true, summary: "Premiere accepted the export for the Adobe Media Encoder queue.", errorCode: null, data: { status: "queued", mode: "video", path: outputPath, timeline: sequence.name, presetPath, note: "Queue acceptance is confirmed; render progress and completion are not exposed by this adapter." }, changed: false };
}

async function resolveSequence(project: Project, timelineId: unknown): Promise<Sequence> {
  if (timelineId === undefined) {
    const active = await project.getActiveSequence();
    if (!active) throw new Error("No active Premiere sequence.");
    return active;
  }
  const id = string(timelineId, "timelineId");
  const match = (await project.getSequences()).find(sequence => sequence.guid.toString() === id);
  if (!match) throw new Error(`Timeline '${id}' was not found in the active project.`);
  return match;
}

function absoluteWindowsPath(value: unknown, name: string): string { const path = string(value, name); if (!/^(?:[A-Za-z]:\\|\\\\)/.test(path) || /[\u0000-\u001f]/.test(path)) throw new Error(`${name} must be an absolute Windows drive or UNC path.`); return path; }
function string(value: unknown, name: string): string { if (typeof value !== "string" || !value.trim()) throw new Error(`${name} must be a non-empty string.`); return value.trim(); }
function failure(summary: string, errorCode: string): Result { return { success: false, summary, errorCode, data: {}, changed: false }; }

import type { premierepro } from "@adobe/premierepro";
import { handleProjectTool } from "./projectAdapter";

type JsonObject = Record<string, unknown>;
type ToolResult = { success: boolean; summary: string; errorCode: string | null; data: JsonObject; changed: boolean };

export async function handleCaptureTool(ppro: premierepro, tool: string, args: JsonObject): Promise<ToolResult | undefined> {
  if (tool === "inspect_timeline") return inspectTimeline(ppro, args);
  if (tool !== "capture_frame") return undefined;
  if (args.mediaRef !== undefined || args.sourceSeconds !== undefined) {
    return failure("capability_unavailable", "Raw source-frame capture is currently unavailable; specify timelineFrame for a composited sequence frame.");
  }
  if (typeof args.timelineFrame !== "number" || !Number.isSafeInteger(args.timelineFrame) || args.timelineFrame < 0) {
    return failure("invalid_arguments", "timelineFrame must be a non-negative integer.");
  }
  if (typeof args.capturePath !== "string" || !/^[A-Za-z]:[\\/].+\.png$/i.test(args.capturePath)) {
    return failure("invalid_capture_path", "The service must allocate a local PNG capture path.");
  }
  const project = await ppro.Project.getActiveProject();
  const sequence = await project?.getActiveSequence();
  if (!sequence) return failure("no_active_sequence", "Open a Premiere sequence first.");

  const [timebase, frameSize, end] = await Promise.all([sequence.getTimebase(), sequence.getFrameSize(), sequence.getEndTime()]);
  const ticks = args.timelineFrame * Number(timebase);
  if (!Number.isSafeInteger(ticks) || !Number.isFinite(Number(timebase)) || Number(timebase) <= 0 || ticks >= end.ticksNumber) {
    return failure("frame_out_of_range", "The requested frame is outside the active sequence.");
  }
  const path = args.capturePath.replace(/\\/g, "/");
  const directory = path.slice(0, path.lastIndexOf("/") + 1);
  const exported = await ppro.Exporter.exportSequenceFrame(sequence, ppro.TickTime.createWithTicks(String(ticks)), path, directory, frameSize.width, frameSize.height);
  if (!exported) return failure("capture_failed", "Premiere rejected the frame capture.");

  const imported = await handleProjectTool(ppro, "import_media", { paths: [args.capturePath] });
  if (!imported?.success) {
    return { success: false, summary: "Capture exported, but Premiere could not import it.", errorCode: "capture_import_failed", data: { path: args.capturePath }, changed: imported?.changed ?? false };
  }
  const assets = Array.isArray(imported.data.assets) ? imported.data.assets : [];
  const asset = assets.length === 1 ? assets[0] as JsonObject : undefined;
  if (!asset || typeof asset.mediaRef !== "string") {
    return { success: false, summary: "The capture was imported, but its unique media reference could not be identified.", errorCode: "capture_media_identity_unverified", data: { path: args.capturePath, ...imported.data }, changed: true };
  }
  return {
    success: true, summary: "Captured and imported a composited Premiere frame.", errorCode: null, changed: true,
    data: { ...imported.data, mediaRef: asset.mediaRef, name: asset.name, path: args.capturePath, mimeType: "image/png", width: frameSize.width, height: frameSize.height,
      capturedFrom: { timelineId: sequence.guid.toString(), timelineFrame: args.timelineFrame } }
  };
}

async function inspectTimeline(ppro: premierepro, args: JsonObject): Promise<ToolResult> {
  const frames = args.frames;
  if (!Array.isArray(frames) || frames.length < 1 || frames.length > 12) {
    return failure("invalid_arguments", "The service must allocate between one and twelve timeline frame requests.");
  }
  const project = await ppro.Project.getActiveProject();
  const sequence = await project?.getActiveSequence();
  if (!sequence) return failure("no_active_sequence", "Open a Premiere sequence first.");
  const [timebase, size, end] = await Promise.all([sequence.getTimebase(), sequence.getFrameSize(), sequence.getEndTime()]);
  const ticksPerFrame = Number(timebase);
  if (!Number.isSafeInteger(ticksPerFrame) || ticksPerFrame <= 0 || size.width <= 0 || size.height <= 0) {
    return failure("invalid_sequence_settings", "Premiere returned invalid sequence geometry or timebase.");
  }
  const scale = Math.min(1, 960 / Math.max(size.width, size.height));
  const width = Math.max(1, Math.round(size.width * scale));
  const height = Math.max(1, Math.round(size.height * scale));
  const validated: Array<{ frame: number; ticks: number; path: string }> = [];
  for (const entry of frames) {
    if (typeof entry !== "object" || entry === null || typeof entry.frame !== "number" || !Number.isSafeInteger(entry.frame) || entry.frame < 0 ||
        typeof entry.path !== "string" || !/^[A-Za-z]:[\\/].+\.png$/i.test(entry.path)) {
      return failure("invalid_arguments", "Each timeline frame requires a non-negative frame number and a service-allocated PNG path.");
    }
    const ticks = entry.frame * ticksPerFrame;
    if (!Number.isSafeInteger(ticks) || ticks >= end.ticksNumber) return failure("frame_out_of_range", "A requested frame is outside the active sequence.");
    validated.push({ frame: entry.frame, ticks, path: entry.path });
  }
  const rendered: JsonObject[] = [];
  for (const entry of validated) {
    const path = entry.path.replace(/\\/g, "/");
    const directory = path.slice(0, path.lastIndexOf("/") + 1);
    const success = await ppro.Exporter.exportSequenceFrame(sequence, ppro.TickTime.createWithTicks(String(entry.ticks)), path, directory, width, height);
    if (!success) return { ...failure("capture_failed", `Premiere could not render timeline frame ${entry.frame}.`), data: { frames: rendered } };
    rendered.push({ frame: entry.frame, path: entry.path, width, height, mimeType: "image/png" });
  }
  return { success: true, summary: "Rendered composited Premiere timeline frames without changing the project.", errorCode: null, changed: false,
    data: { timelineId: sequence.guid.toString(), frames: rendered, sourceWidth: size.width, sourceHeight: size.height, coordinateGrid: false } };
}

function failure(errorCode: string, summary: string): ToolResult {
  return { success: false, summary, errorCode, data: {}, changed: false };
}

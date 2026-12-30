import type { Action, Marker, premierepro, Sequence } from "@adobe/premierepro";

type JsonObject = Record<string, unknown>;
type ToolResult = { success: boolean; summary: string; errorCode: string | null; data: JsonObject; changed: boolean };

export async function readSequenceMarkers(ppro: premierepro, sequence: Sequence): Promise<JsonObject[]> {
  const ticksPerFrame = await frameTimebase(sequence);
  const markers = await ppro.Markers.getMarkers(sequence);
  return markers.getMarkers().map(marker => describe(marker, ticksPerFrame));
}

export async function handleMarkerTool(ppro: premierepro, tool: string, args: JsonObject): Promise<ToolResult | undefined> {
  if (tool !== "manage_markers") return undefined;
  const project = await ppro.Project.getActiveProject();
  const sequence = await project?.getActiveSequence();
  if (!project || !sequence) return failure("no_active_sequence", "Open a Premiere sequence first.");
  const ticksPerFrame = await frameTimebase(sequence);
  const collection = await ppro.Markers.getMarkers(sequence);
  const markers = collection.getMarkers();
  if (args.action === "list") return success("Sequence markers.", { markers: markers.map(marker => describe(marker, ticksPerFrame)) }, false);
  if (args.status !== undefined || args.color !== undefined) {
    return failure("capability_unavailable", "Premiere markers do not expose Palmier review status or arbitrary hex colors. Use Premiere's native marker color index for updates.");
  }

  let actions: Action[];
  if (args.action === "create") {
    if (args.colorIndex !== undefined) return failure("capability_unavailable", "Set the native color index in a separate marker update after creation.");
    const name = markerName(args.name);
    const start = frameTick(ppro, args.startFrame, ticksPerFrame, "startFrame");
    const duration = frameTick(ppro, args.durationFrames ?? 0, ticksPerFrame, "durationFrames");
    const comment = stringValue(args.comment ?? "", "comment");
    actions = [collection.createAddMarkerAction(name, ppro.Marker.MARKER_TYPE_COMMENT, start, duration, comment)];
  } else if (args.action === "update" || args.action === "delete") {
    const markerId = stringValue(args.markerId, "markerId");
    const marker = markers.find(item => item.guid.toString() === markerId);
    if (!marker) return failure("marker_not_found", `No marker matches ${markerId}.`);
    if (args.action === "delete") {
      actions = [collection.createRemoveMarkerAction(marker)];
    } else {
      actions = [];
      const name = args.name === undefined ? undefined : markerName(args.name);
      const start = args.startFrame === undefined ? undefined : frameTick(ppro, args.startFrame, ticksPerFrame, "startFrame");
      const duration = args.durationFrames === undefined ? undefined : frameTick(ppro, args.durationFrames, ticksPerFrame, "durationFrames");
      const comment = args.comment === undefined ? undefined : stringValue(args.comment, "comment");
      const color = args.colorIndex === undefined ? undefined : integer(args.colorIndex, "colorIndex");
      if (color !== undefined && color > 7) throw new Error("colorIndex must be between 0 and 7.");
      if (name !== undefined) actions.push(marker.createSetNameAction(name));
      if (start !== undefined) actions.push(collection.createMoveMarkerAction(marker, start));
      if (duration !== undefined) actions.push(marker.createSetDurationAction(duration));
      if (comment !== undefined) actions.push(marker.createSetCommentsAction(comment));
      if (color !== undefined) actions.push(marker.createSetColorByIndexAction(color));
      if (actions.length === 0) return failure("invalid_arguments", "Provide at least one marker field to update.");
    }
  } else {
    return failure("invalid_arguments", "Marker action must be list, create, update, or delete.");
  }

  let committed = false;
  project.lockedAccess(() => {
    committed = project.executeTransaction(compound => {
      for (const action of actions) compound.addAction(action);
    }, "Palmier markers");
  });
  if (!committed) return failure("transaction_rejected", "Premiere rejected the marker transaction.");
  const changedMarkers = (await ppro.Markers.getMarkers(sequence)).getMarkers().map(marker => describe(marker, ticksPerFrame));
  return success("Marker transaction applied.", { markers: changedMarkers }, true);
}

async function frameTimebase(sequence: Sequence): Promise<number> {
  const value = Number(await sequence.getTimebase());
  if (!Number.isSafeInteger(value) || value <= 0) throw new Error("Premiere returned an invalid sequence timebase.");
  return value;
}

function describe(marker: Marker, ticksPerFrame: number): JsonObject {
  const startTicks = marker.getStart().ticksNumber;
  const durationTicks = marker.getDuration().ticksNumber;
  return {
    id: marker.guid.toString(), name: marker.getName(), comment: marker.getComments(),
    startFrame: startTicks / ticksPerFrame, durationFrames: durationTicks / ticksPerFrame,
    startTicks, durationTicks, colorIndex: marker.getColorIndex(), type: marker.getType()
  };
}

function frameTick(ppro: premierepro, frame: unknown, timebase: number, label: string) {
  const value = integer(frame, label);
  const ticks = value * timebase;
  if (!Number.isSafeInteger(ticks)) throw new Error(`${label} exceeds Premiere's supported time range.`);
  return ppro.TickTime.createWithTicks(String(ticks));
}

function integer(value: unknown, label: string): number {
  if (typeof value !== "number" || !Number.isSafeInteger(value) || value < 0) throw new Error(`${label} must be a non-negative integer.`);
  return value;
}

function stringValue(value: unknown, label: string): string {
  if (typeof value !== "string") throw new Error(`${label} must be a string.`);
  return value;
}

function markerName(value: unknown): string {
  const name = stringValue(value, "name").trim();
  if (!name || /[\r\n]/.test(name) || name.length > 200) throw new Error("Marker name must be a non-empty single line of at most 200 characters.");
  return name;
}

function failure(errorCode: string, summary: string): ToolResult {
  return { success: false, summary, errorCode, data: {}, changed: false };
}

function success(summary: string, data: JsonObject, changed: boolean): ToolResult {
  return { success: true, summary, errorCode: null, data, changed };
}

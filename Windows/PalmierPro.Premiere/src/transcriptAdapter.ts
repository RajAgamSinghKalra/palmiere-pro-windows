import type { ClipProjectItem, FolderItem, premierepro, ProjectItem } from "@adobe/premierepro";
import { canonicalClipId } from "./timelineAdapter";

type JsonObject = Record<string, unknown>;
type ToolResult = { success: boolean; summary: string; errorCode: string | null; data: JsonObject; changed: boolean };
type TranscriptRuntime = premierepro["Transcript"] & {
  transcribeClipProjectItem?: (item: ClipProjectItem, options?: { language?: string }) => Promise<boolean>;
  isLanguagePackAvailable?: (language: string) => boolean;
};

export async function handleTranscriptTool(ppro: premierepro, tool: string, args: JsonObject): Promise<ToolResult | undefined> {
  if (tool !== "get_transcript") return undefined;
  const api = ppro.Transcript as TranscriptRuntime;
  if (args.action === "languages") return success("Premiere transcription languages.", { languages: api.querySupportedLanguages() });
  if (args.startFrame !== undefined || args.endFrame !== undefined || args.granularity !== undefined || args.trackIndex !== undefined) {
    return failure("capability_unavailable", "Timeline-window transcript mapping is unavailable. Request an individual mediaRef or clipId for its existing source transcript.");
  }
  const project = await ppro.Project.getActiveProject();
  if (!project) return failure("no_active_project", "Open a Premiere project first.");
  if ((typeof args.mediaRef === "string") === (typeof args.clipId === "string")) {
    return failure("invalid_arguments", "Specify exactly one source mediaRef or timeline clipId.");
  }

  let item: ProjectItem | undefined;
  let timelineClip: JsonObject | undefined;
  if (typeof args.mediaRef === "string") {
    item = await findMedia(await project.getRootItem(), ppro, args.mediaRef);
  } else {
    const sequence = await project.getActiveSequence();
    if (!sequence) return failure("no_active_sequence", "Open a Premiere sequence first.");
    for (const type of ["video", "audio"] as const) {
      const count = type === "video" ? await sequence.getVideoTrackCount() : await sequence.getAudioTrackCount();
      for (let index = 0; index < count && !item; index++) {
        const track = type === "video" ? await sequence.getVideoTrack(index) : await sequence.getAudioTrack(index);
        for (const clip of track.getTrackItems(ppro.Constants.TrackItemType.CLIP, false)) {
          const [media, start] = await Promise.all([clip.getProjectItem(), clip.getStartTime()]);
          const id = canonicalClipId(type, track.id, index, media.getId(), start.ticksNumber);
          if (id !== args.clipId) continue;
          const [end, inPoint, outPoint, speed] = await Promise.all([clip.getEndTime(), clip.getInPoint(), clip.getOutPoint(), clip.getSpeed()]);
          item = media;
          timelineClip = { clipId: id, timelineId: sequence.guid.toString(), startTicks: start.ticksNumber,
            endTicks: end.ticksNumber, inTicks: inPoint.ticksNumber, outTicks: outPoint.ticksNumber, speed };
          break;
        }
      }
      if (item) break;
    }
  }
  if (!item || item.type === ppro.ProjectItem.TYPE_BIN) return failure("media_not_found", "The requested clip or media item does not exist.");
  const source = ppro.ClipProjectItem.cast(item);
  let changed = false;
  if (!api.hasTranscript(source)) {
    if (args.transcribe !== true) return failure("transcript_unavailable", "The source has no Premiere transcript. Transcribe it in Premiere or explicitly request transcribe: true.");
    if (typeof api.transcribeClipProjectItem !== "function") return failure("capability_unavailable", "This Premiere host does not expose programmatic transcription.");
    if (args.language !== undefined && (typeof args.language !== "string" || !api.querySupportedLanguages().some(language => language.languageCode === args.language))) {
      return failure("invalid_arguments", "language must be a supported Premiere transcription language code.");
    }
    if (typeof args.language === "string" && api.isLanguagePackAvailable && !api.isLanguagePackAvailable(args.language)) {
      return failure("language_pack_unavailable", "The requested Premiere language pack is unavailable.");
    }
    if (!await api.transcribeClipProjectItem(source, typeof args.language === "string" ? { language: args.language } : undefined)) {
      return failure("transcription_failed", "Premiere did not complete transcription.");
    }
    changed = true;
  }
  const json = await api.exportToJSON(source);
  if (json.length > 200_000) return { ...failure("transcript_too_large", "The native transcript exceeds the current bridge response budget."), changed };
  let transcript: unknown;
  try { transcript = JSON.parse(json); }
  catch { return { ...failure("transcript_parse_failed", "Premiere did not return valid transcript JSON."), changed }; }
  return { success: true, summary: "Returned Premiere's source transcript. Timeline frame mapping and word-edit indices are unavailable.", errorCode: null, changed,
    data: { mediaRef: item.getId(), sourceName: item.name, transcriptionSource: "premiere", timeDomain: "source", transcript, ...(timelineClip ? { timelineClip } : {}) } };
}

async function findMedia(root: FolderItem, ppro: premierepro, id: string): Promise<ProjectItem | undefined> {
  const visited = new Set<string>();
  const visit = async (folder: FolderItem): Promise<ProjectItem | undefined> => {
    for (const item of await folder.getItems()) {
      if (visited.has(item.getId())) continue;
      visited.add(item.getId());
      if (item.getId() === id) return item;
      if (item.type === ppro.ProjectItem.TYPE_BIN) {
        const match = await visit(ppro.FolderItem.cast(item));
        if (match) return match;
      }
    }
    return undefined;
  };
  return visit(root);
}

function failure(errorCode: string, summary: string): ToolResult {
  return { success: false, summary, errorCode, data: {}, changed: false };
}

function success(summary: string, data: JsonObject): ToolResult {
  return { success: true, summary, errorCode: null, data, changed: false };
}

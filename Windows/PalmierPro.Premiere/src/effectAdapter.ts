import { canonicalClipId } from "./timelineAdapter";

type Action = import("@adobe/premierepro").Action;
type VideoClip = import("@adobe/premierepro").VideoClipTrackItem;
type Project = import("@adobe/premierepro").Project;
type Sequence = import("@adobe/premierepro").Sequence;
type Premiere = import("@adobe/premierepro").premierepro;
type Json = Record<string, unknown>;
type Result = { success: boolean; summary: string; errorCode: string | null; data: Json; changed: boolean };

/** Handles the small subset that maps directly to Premiere's typed component-chain API. */
export async function handleEffectTool(ppro: Premiere, tool: string, args: Record<string, unknown>): Promise<Result | undefined> {
  const known = ["apply_effect", "discover_effects", "set_keyframes", "copy_clip_settings", "swap_clip_media", "apply_color", "inspect_color"];
  if (!known.includes(tool)) return undefined;
  if (tool === "discover_effects") {
    try {
      rejectUnknown(args, [], "discover_effects");
      const [matchNames, displayNames] = await Promise.all([ppro.VideoFilterFactory.getMatchNames(), ppro.VideoFilterFactory.getDisplayNames()]);
      return success("Returned Premiere video effect discovery data.", { matchNames, displayNames }, false);
    } catch (error) { return failure("invalid_or_rejected_request", error instanceof Error ? error.message : String(error)); }
  }
  if (tool === "set_keyframes") {
    try {
      const project = await ppro.Project.getActiveProject();
      const sequence = project ? await project.getActiveSequence() : null;
      if (!project || !sequence) return failure("no_active_sequence", "Open a Premiere sequence first.");
      return await setComponentKeyframes(ppro, project, sequence, args);
    } catch (error) { return failure("invalid_or_rejected_request", error instanceof Error ? error.message : String(error)); }
  }
  if (tool === "inspect_color") {
    try {
      const project = await ppro.Project.getActiveProject();
      const sequence = project ? await project.getActiveSequence() : null;
      if (!project || !sequence) return failure("no_active_sequence", "Open a Premiere sequence first.");
      return await inspectColor(ppro, sequence, args);
    } catch (error) { return failure("invalid_or_rejected_request", error instanceof Error ? error.message : String(error)); }
  }
  if (tool === "copy_clip_settings") {
    try {
      const project = await ppro.Project.getActiveProject();
      const sequence = project ? await project.getActiveSequence() : null;
      if (!project || !sequence) return failure("no_active_sequence", "Open a Premiere sequence first.");
      return await copyStaticParameters(ppro, project, sequence, args);
    } catch (error) { return failure("invalid_or_rejected_request", error instanceof Error ? error.message : String(error)); }
  }
  if (tool === "apply_color") {
    try {
      rejectUnknown(args, ["clipIds", "effectType", "params"], "apply_color");
      const effectType = string(args.effectType, "effectType");
      if (!/lumetri/i.test(effectType)) throw new Error("apply_color accepts only an exact Premiere effect match name containing 'Lumetri'. Use discover_effects to find the installed match name.");
      const params = object(args.params, "params");
      if (!Object.keys(params).length) throw new Error("apply_color requires one or more explicit numeric Lumetri component parameters.");
      return await handleEffectTool(ppro, "apply_effect", { clipIds: args.clipIds, effects: [{ type: effectType, params }] }) as Result;
    } catch (error) { return failure("invalid_or_rejected_request", error instanceof Error ? error.message : String(error)); }
  }
  if (tool !== "apply_effect") {
    const reasons: Record<string, string> = {
      swap_clip_media: "Premiere 26.3 has no typed replace-media action that preserves clip timing and trims.",
    };
    return failure("capability_unavailable", `${reasons[tool]} No changes were made.`);
  }
  try {
    const project = await ppro.Project.getActiveProject();
    const sequence = project ? await project.getActiveSequence() : null;
    if (!project || !sequence) return failure("no_active_sequence", "Open a Premiere sequence first.");
    return await applyEffect(ppro, project, sequence, args);
  } catch (error) {
    return failure("invalid_or_rejected_request", error instanceof Error ? error.message : String(error));
  }
}

async function applyEffect(ppro: Premiere, project: Project, sequence: Sequence, args: Json): Promise<Result> {
  rejectUnknown(args, ["clipIds", "effects", "remove"], "apply_effect");
  const ids = stringArray(args.clipIds, "clipIds");
  const effects = args.effects === undefined ? [] : nonEmptyOrEmptyArray(args.effects, "effects");
  const removals = args.remove === undefined ? [] : stringArray(args.remove, "remove");
  if (!effects.length && !removals.length) throw new Error("Provide effects to add/update or types to remove.");
  const targetClips = await findVideoClips(ppro, sequence, ids);
  const matchNames = new Set(await ppro.VideoFilterFactory.getMatchNames());
  const parsed = effects.map((raw, index) => {
    const effect = object(raw, `effects[${index}]`);
    rejectUnknown(effect, ["type", "params", "enabled"], `effects[${index}]`);
    const type = string(effect.type, `effects[${index}].type`);
    if (type.startsWith("color.")) throw new Error("Color grades require apply_color, which this Premiere adapter does not support.");
    if (!matchNames.has(type)) throw new Error(`'${type}' is not a Premiere video effect match name returned by VideoFilterFactory.`);
    if (effect.enabled !== undefined) throw new Error("Premiere 26.3 does not expose a typed effect bypass action; omit enabled and remove an effect to disable it.");
    const params = effect.params === undefined ? {} : object(effect.params, `effects[${index}].params`);
    for (const [name, value] of Object.entries(params)) if (typeof value !== "number" || !Number.isFinite(value)) throw new Error(`effects[${index}].params.${name} must be a finite number.`);
    return { type, params };
  });
  const removeNames = removals.map((value, index) => string(value, `remove[${index}]`));
  if (new Set([...parsed.map(item => item.type), ...removeNames]).size !== parsed.length + removeNames.length) throw new Error("Effect types must not be repeated in effects or remove.");

  const actions: Action[] = [];
  let changedCount = 0;
  for (const clip of targetClips) {
    const chain = await clip.getComponentChain();
    const components = [];
    for (let index = 0; index < chain.getComponentCount(); index++) components.push(chain.getComponentAtIndex(index));
    const names = await Promise.all(components.map(component => component.getMatchName()));
    for (const type of removeNames) {
      if (isIntrinsicComponent(type)) throw new Error(`Refusing to remove intrinsic '${type}' component.`);
      const matches = components.filter((_, index) => names[index] === type);
      if (matches.length > 1) throw new Error(`Clip has multiple '${type}' components; refusing an ambiguous removal.`);
      if (matches[0]) { actions.push(chain.createRemoveComponentAction(matches[0])); changedCount++; }
    }
    for (const effect of parsed) {
      const matches = components.filter((_, index) => names[index] === effect.type);
      if (matches.length > 1) throw new Error(`Clip has multiple '${effect.type}' components; refusing an ambiguous update.`);
      const existing = matches[0];
      if (!existing) {
        if (Object.keys(effect.params).length) throw new Error(`Premiere's typed factory does not expose parameters on a newly created '${effect.type}' component; add it without params, then update it in a later call.`);
        const created = await ppro.VideoFilterFactory.createComponent(effect.type);
        actions.push(chain.createAppendComponentAction(created));
        changedCount++;
        continue;
      }
      const component = existing;
      const count = component.getParamCount();
      const paramMap = new Map<string, import("@adobe/premierepro").ComponentParam>();
      for (let i = 0; i < count; i++) {
        const param = component.getParam(i);
        if (paramMap.has(param.displayName)) throw new Error(`Effect '${effect.type}' has duplicate parameter display name '${param.displayName}'; named update is ambiguous.`);
        paramMap.set(param.displayName, param);
      }
      for (const [name, value] of Object.entries(effect.params)) {
        const param = paramMap.get(name);
        if (!param) throw new Error(`Effect '${effect.type}' has no parameter named '${name}'. Use Premiere's exact component parameter display name.`);
        if (typeof value !== "number" || !Number.isFinite(value)) throw new Error(`Effect parameter '${name}' must be a finite number.`);
        if (param.isTimeVarying()) throw new Error(`Effect parameter '${name}' already has keyframes; use set_keyframes with an explicit replacement plan.`);
        actions.push(param.createSetValueAction(param.createKeyframe(value)));
        changedCount++;
      }
    }
  }
  if (!actions.length) return success("No matching effects were present; no changes made.", { changedCount: 0 }, false);
  transact(project, actions, "Palmier apply effects");
  return success(`Applied effect actions to ${targetClips.length} clip(s).`, { changedCount, clipIds: ids });
}

async function inspectColor(ppro: Premiere, sequence: Sequence, args: Json): Promise<Result> {
  rejectUnknown(args, ["clipIds", "effectTypes"], "inspect_color");
  const ids = stringArray(args.clipIds, "clipIds");
  const types = args.effectTypes === undefined ? undefined : stringArray(args.effectTypes, "effectTypes");
  const clips = await findVideoClips(ppro, sequence, ids);
  const inspected = [] as Json[];
  for (let index = 0; index < clips.length; index++) {
    const clip = clips[index];
    if (!clip) throw new Error(`Clip '${ids[index]}' was not found.`);
    const chain = await clip.getComponentChain();
    const components = [];
    for (let componentIndex = 0; componentIndex < chain.getComponentCount(); componentIndex++) components.push(chain.getComponentAtIndex(componentIndex));
    const componentData = [] as Json[];
    const seen = new Set<string>();
    for (const component of components) {
      const matchName = await component.getMatchName();
      if (types && !types.includes(matchName)) continue;
      if (!types && !/lumetri/i.test(matchName)) continue;
      if (seen.has(matchName)) throw new Error(`Clip '${ids[index]}' has multiple '${matchName}' components; inspection is ambiguous.`);
      seen.add(matchName);
      const params = [] as Json[];
      const paramNames = new Set<string>();
      for (let paramIndex = 0; paramIndex < component.getParamCount(); paramIndex++) {
        const param = component.getParam(paramIndex);
        if (paramNames.has(param.displayName)) throw new Error(`Effect '${matchName}' has duplicate parameter display name '${param.displayName}'.`);
        paramNames.add(param.displayName);
        const animated = param.isTimeVarying();
        const details: Json = { name: param.displayName, animated, keyframesSupported: await param.areKeyframesSupported() };
        if (!animated) {
          const value = (await param.getStartValue()).value.value;
          details.valueType = typeof value;
          if (typeof value === "number" || typeof value === "string" || typeof value === "boolean") details.value = value;
        }
        params.push(details);
      }
      componentData.push({ matchName, displayName: await component.getDisplayName(), params });
    }
    inspected.push({ clipId: ids[index], components: componentData });
  }
  return success("Returned native Premiere component parameter metadata. Animated values are reported without sampling.", { clips: inspected }, false);
}

async function copyStaticParameters(ppro: Premiere, project: Project, sequence: Sequence, args: Json): Promise<Result> {
  rejectUnknown(args, ["sourceClipId", "targetClipIds", "components"], "copy_clip_settings");
  const sourceId = string(args.sourceClipId, "sourceClipId");
  const targetIds = stringArray(args.targetClipIds, "targetClipIds");
  if (targetIds.includes(sourceId)) throw new Error("sourceClipId cannot also be a targetClipId.");
  const rawComponents = nonEmptyOrEmptyArray(args.components, "components");
  if (!rawComponents.length) throw new Error("components must list the effect match names and parameter names to copy.");
  const specs = rawComponents.map((raw, index) => {
    const spec = object(raw, `components[${index}]`);
    rejectUnknown(spec, ["type", "params"], `components[${index}]`);
    const type = string(spec.type, `components[${index}].type`);
    if (isIntrinsicComponent(type)) throw new Error(`Copying intrinsic '${type}' parameters is unsupported.`);
    const params = stringArray(spec.params, `components[${index}].params`);
    if (new Set(params).size !== params.length) throw new Error(`components[${index}].params contains duplicate names.`);
    return { type, params };
  });
  if (new Set(specs.map(spec => spec.type)).size !== specs.length) throw new Error("components must not repeat an effect type.");
  const clips = await findVideoClips(ppro, sequence, [sourceId, ...targetIds]);
  const source = clips[0];
  if (!source) throw new Error(`Source clip '${sourceId}' was not found.`);
  const sourceValues = new Map<string, number>();
  const sourceChain = await source.getComponentChain();
  const sourceComponents = await componentsByMatchName(sourceChain);
  for (const spec of specs) {
    const component = await uniqueComponent(sourceComponents, spec.type, `source clip '${sourceId}'`);
    for (const name of spec.params) {
      const param = uniqueParam(component, name, spec.type);
      if (param.isTimeVarying()) throw new Error(`Source '${spec.type}.${name}' is animated; only static numeric values can be copied.`);
      const value = (await param.getStartValue()).value.value;
      if (typeof value !== "number" || !Number.isFinite(value)) throw new Error(`Source '${spec.type}.${name}' is not a finite numeric parameter.`);
      sourceValues.set(`${spec.type}\u0000${name}`, value);
    }
  }
  const actions: Action[] = [];
  let copiedCount = 0;
  for (let targetIndex = 1; targetIndex < clips.length; targetIndex++) {
    const target = clips[targetIndex];
    if (!target) throw new Error(`Target clip '${targetIds[targetIndex - 1]}' was not found.`);
    const chain = await target.getComponentChain();
    const targetComponents = await componentsByMatchName(chain);
    for (const spec of specs) {
      const component = await uniqueComponent(targetComponents, spec.type, `target clip '${targetIds[targetIndex - 1]}'`);
      for (const name of spec.params) {
        const param = uniqueParam(component, name, spec.type);
        if (param.isTimeVarying()) throw new Error(`Target '${spec.type}.${name}' is animated; refusing to overwrite it.`);
        const value = sourceValues.get(`${spec.type}\u0000${name}`);
        if (value === undefined) throw new Error(`No static numeric source value was read for '${spec.type}.${name}'.`);
        const current = (await param.getStartValue()).value.value;
        if (typeof current !== "number" || !Number.isFinite(current)) throw new Error(`Target '${spec.type}.${name}' is not a finite numeric parameter.`);
        if (current === value) continue;
        actions.push(param.createSetValueAction(param.createKeyframe(value)));
        copiedCount++;
      }
    }
  }
  if (!actions.length) return success("Selected target parameters already match the source; no changes made.", { copiedCount: 0 }, false);
  transact(project, actions, "Palmier copy static effect parameters");
  return success(`Copied ${copiedCount} static numeric component parameter value(s).`, { sourceClipId: sourceId, targetClipIds: targetIds, copiedCount });
}

async function componentsByMatchName(chain: import("@adobe/premierepro").VideoComponentChain): Promise<import("@adobe/premierepro").Component[]> {
  const components: import("@adobe/premierepro").Component[] = [];
  for (let index = 0; index < chain.getComponentCount(); index++) components.push(chain.getComponentAtIndex(index));
  return components;
}

async function uniqueComponent(components: import("@adobe/premierepro").Component[], type: string, owner: string): Promise<import("@adobe/premierepro").Component> {
  const names = await Promise.all(components.map(component => component.getMatchName()));
  const matches = components.filter((_, index) => names[index] === type);
  if (matches.length !== 1) throw new Error(matches.length ? `${owner} has multiple '${type}' components.` : `${owner} has no '${type}' component.`);
  const component = matches[0];
  if (!component) throw new Error(`${owner} has no '${type}' component.`);
  return component;
}

function uniqueParam(component: import("@adobe/premierepro").Component, name: string, type: string): import("@adobe/premierepro").ComponentParam {
  const matches = Array.from({ length: component.getParamCount() }, (_, index) => component.getParam(index)).filter(param => param.displayName === name);
  if (matches.length !== 1) throw new Error(matches.length ? `Effect '${type}' has duplicate parameter display name '${name}'.` : `Effect '${type}' has no parameter named '${name}'.`);
  const param = matches[0];
  if (!param) throw new Error(`Effect '${type}' has no parameter named '${name}'.`);
  return param;
}

async function setComponentKeyframes(ppro: Premiere, project: Project, sequence: Sequence, args: Json): Promise<Result> {
  rejectUnknown(args, ["clipIds", "effectType", "paramName", "keyframes"], "set_keyframes");
  const ids = stringArray(args.clipIds, "clipIds");
  const effectType = string(args.effectType, "effectType");
  const paramName = string(args.paramName, "paramName");
  if (!Array.isArray(args.keyframes) || args.keyframes.length === 0) throw new Error("keyframes must be a non-empty array.");
  const keyframes = args.keyframes.map((raw, index) => {
    const key = object(raw, `keyframes[${index}]`);
    rejectUnknown(key, ["timeTicks", "value"], `keyframes[${index}]`);
    const timeTicks = string(key.timeTicks, `keyframes[${index}].timeTicks`);
    if (!/^-?\d+$/.test(timeTicks)) throw new Error(`keyframes[${index}].timeTicks must be a base-10 tick string.`);
    if (typeof key.value !== "number" || !Number.isFinite(key.value)) throw new Error(`keyframes[${index}].value must be a finite number.`);
    return { timeTicks, value: key.value };
  });
  if (new Set(keyframes.map(key => key.timeTicks)).size !== keyframes.length) throw new Error("Keyframe times must be unique.");
  const targets = await findVideoClips(ppro, sequence, ids);
  const actions: Action[] = [];
  for (const clip of targets) {
    const chain = await clip.getComponentChain();
    const components = [];
    for (let index = 0; index < chain.getComponentCount(); index++) components.push(chain.getComponentAtIndex(index));
    const matches = [] as typeof components;
    for (const component of components) if (await component.getMatchName() === effectType) matches.push(component);
    if (matches.length !== 1) throw new Error(matches.length ? `Clip has multiple '${effectType}' components; refusing an ambiguous keyframe update.` : `Clip has no '${effectType}' component.`);
    const component = matches[0];
    if (!component) throw new Error(`Clip has no '${effectType}' component.`);
    const params = Array.from({ length: component.getParamCount() }, (_, index) => component.getParam(index));
    const named = params.filter(param => param.displayName === paramName);
    if (named.length !== 1) throw new Error(named.length ? `Effect '${effectType}' has duplicate parameter display name '${paramName}'.` : `Effect '${effectType}' has no parameter named '${paramName}'.`);
    const param = named[0];
    if (!param) throw new Error(`Effect '${effectType}' has no parameter named '${paramName}'.`);
    if (!await param.areKeyframesSupported()) throw new Error(`Effect parameter '${paramName}' does not support keyframes.`);
    if (param.isTimeVarying()) throw new Error(`Effect parameter '${paramName}' already has keyframes; refusing to merge or replace them implicitly.`);
    actions.push(param.createSetTimeVaryingAction(true));
    for (const key of keyframes) {
      const frame = param.createKeyframe(key.value);
      frame.position = ppro.TickTime.createWithTicks(key.timeTicks);
      actions.push(param.createAddKeyframeAction(frame));
    }
  }
  transact(project, actions, "Palmier set effect keyframes");
  return success(`Set ${keyframes.length} keyframe(s) on ${targets.length} clip(s).`, { clipIds: ids, effectType, paramName, keyframeCount: keyframes.length });
}

function isIntrinsicComponent(matchName: string): boolean {
  return matchName === "ADBE Motion" || matchName === "ADBE Opacity";
}

async function findVideoClips(ppro: Premiere, sequence: Sequence, ids: string[]): Promise<VideoClip[]> {
  const all: Array<{ id: string; clip: VideoClip | import("@adobe/premierepro").AudioClipTrackItem; kind: "video" | "audio" }> = [];
  for (let index = 0; index < await sequence.getVideoTrackCount(); index++) {
    const track = await sequence.getVideoTrack(index);
    for (const clip of track.getTrackItems(ppro.Constants.TrackItemType.CLIP, false)) {
      const [start, item] = await Promise.all([clip.getStartTime(), clip.getProjectItem()]);
      all.push({ id: canonicalClipId("video", track.id, index, item.getId(), start.ticksNumber), clip, kind: "video" });
    }
  }
  for (let index = 0; index < await sequence.getAudioTrackCount(); index++) {
    const track = await sequence.getAudioTrack(index);
    for (const clip of track.getTrackItems(ppro.Constants.TrackItemType.CLIP, false)) {
      const [start, item] = await Promise.all([clip.getStartTime(), clip.getProjectItem()]);
      all.push({ id: canonicalClipId("audio", track.id, index, item.getId(), start.ticksNumber), clip, kind: "audio" });
    }
  }
  const byId = new Map(all.map(item => [item.id, item]));
  if (new Set(ids).size !== ids.length) throw new Error("clipIds must not contain duplicates.");
  return ids.map(id => {
    const item = byId.get(id);
    if (!item) throw new Error(`Clip '${id}' is stale or is not present in the active sequence.`);
    if (item.kind !== "video") throw new Error(`Clip '${id}' is audio; only video clips have a typed Premiere video effect chain.`);
    return item.clip as VideoClip;
  });
}

function transact(project: Project, actions: Action[], label: string): void {
  let committed = false;
  project.lockedAccess(() => { committed = project.executeTransaction(compound => { for (const action of actions) compound.addAction(action); }, label); });
  if (!committed) throw new Error("Premiere rejected the effect transaction.");
}
function object(value: unknown, name: string): Json { if (typeof value !== "object" || value === null || Array.isArray(value)) throw new Error(`${name} must be an object.`); return value as Json; }
function nonEmptyOrEmptyArray(value: unknown, name: string): unknown[] { if (!Array.isArray(value)) throw new Error(`${name} must be an array.`); return value; }
function stringArray(value: unknown, name: string): string[] { if (!Array.isArray(value) || !value.length) throw new Error(`${name} must be a non-empty array.`); return value.map((item, index) => string(item, `${name}[${index}]`)); }
function string(value: unknown, name: string): string { if (typeof value !== "string" || !value.trim()) throw new Error(`${name} must be a non-empty string.`); return value; }
function rejectUnknown(value: Json, allowed: string[], name: string): void { const key = Object.keys(value).find(item => !allowed.includes(item)); if (key) throw new Error(`${name} field '${key}' is unsupported.`); }
function failure(errorCode: string, summary: string): Result { return { success: false, summary, errorCode, data: {}, changed: false }; }
function success(summary: string, data: Json, changed = true): Result { return { success: true, summary, errorCode: null, data, changed }; }

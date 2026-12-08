import * as input from "cs2/input";
import { ModRegistrar } from "cs2/modding";

export let focusDisabledKey = input.FOCUS_DISABLED;

export const initializeFocus: ModRegistrar = (modules) => {
    focusDisabledKey = modules.registry.get("game-ui/common/focus/focus-key.ts")?.FOCUS_DISABLED ??
        input.FOCUS_DISABLED;
};

import { ModRegistrar } from "cs2/modding";
import { GlobalUndoOverlay, GlobalUndoTopButton } from "mods/global-undo-hud";
import { initializeFocus } from "mods/focus";

const register: ModRegistrar = (modules) => {
    initializeFocus(modules);
    modules.append("GameTopLeft", GlobalUndoTopButton);
    modules.append("Game", GlobalUndoOverlay);
};

export default register;

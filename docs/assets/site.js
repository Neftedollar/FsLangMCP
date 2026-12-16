(() => {
    const mainItems = document.querySelector(
        ".nacara-navbar__items:not(.nacara-navbar__items--end)",
    );

    // Nacara 3 beta renders role=navigation directly on a ul, which suppresses
    // the list semantics of its li children. Preserve both landmarks.
    if (mainItems?.getAttribute("role") === "navigation") {
        const navigation = document.createElement("nav");
        navigation.setAttribute(
            "aria-label",
            mainItems.getAttribute("aria-label") || "Main",
        );
        mainItems.removeAttribute("role");
        mainItems.removeAttribute("aria-label");
        mainItems.before(navigation);
        navigation.appendChild(mainItems);
    }

    const search = document.querySelector(".nacara-search__trigger");
    const searchLabel = search?.textContent?.replace(/\s+/g, " ").trim();

    if (search && searchLabel) {
        search.setAttribute("aria-label", searchLabel);
    }

    const colourScheme = document.querySelector("[data-nacara-theme]");

    if (colourScheme) {
        colourScheme.id = "nacara-colour-scheme";
        colourScheme.setAttribute("name", "colour-scheme");
    }

    // The unenhanced page shows every example and both selectable commands.
    const switcher = document.querySelector(".workbench .switcher");
    if (switcher) {
        const buttons = switcher.querySelectorAll("button");
        const selectResult = (selected) => {
            for (const button of buttons) {
                const panel = document.getElementById(button.getAttribute("aria-controls"));
                button.setAttribute("aria-pressed", String(button === selected));
                panel.hidden = button !== selected;
            }
        };
        for (const button of buttons) {
            button.addEventListener("click", () => selectResult(button));
        }
        selectResult(buttons[0]);
        switcher.hidden = false;
    }

    if (navigator.clipboard?.writeText) {
        const status = document.querySelector(".commands [role=status]");
        for (const button of document.querySelectorAll(".command button")) {
            const command = button.previousElementSibling;
            button.hidden = false;
            button.addEventListener("click", async () => {
                status.textContent = "";
                try {
                    await navigator.clipboard.writeText(command.textContent);
                    status.textContent = "Copied: " + command.textContent;
                } catch {
                    status.textContent = "Copy unavailable. Select the command and copy it manually.";
                }
            });
        }
    }
})();

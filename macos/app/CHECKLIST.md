# Limen: two-minute checklist (for you, in person)

**Please do this one yourself, with your own eyes and hands, not through an agent or a script.** An agent running in Terminal cannot see the screen or use the pointer, and every item below needs one of them. Answer each line with a word or two. If something looks wrong, a screenshot helps.

If you let an AI agent (for example Codex, with its computer use) operate your Mac for the rest of the test, that's fine, but **please look at items 7, 14 and 15 yourself**: they are about how things look, and an agent's "looks fine" is not enough there.

Only the last item (the diagnostic) can be pasted for you. The diagnostic now also says where the app's CPU goes, so please let the app run for a few minutes before you copy it.

1. **The drawer.** Is there a column of round characters on the right edge of your main screen? How many? Does each match a model family you use (Claude, GPT, Gemini, Grok, Kimi, DeepSeek)?
2. **The icon.** In Finder, in Spotlight (press Command-Space and type Limen) and in Settings > General > About: does Limen show a purple robot head on a cream rounded square, not a blank page? Spotlight should list **one** Limen, not two.
3. **Hover.** Rest the pointer on a character for a second. Does a card open with the agent's name, quota bars and token counts?
4. **Click.** Click a character. Does Settings open?
5. **Right-click.** Right-click a character. Does a menu open (Shown models, Look, ...)?
6. **Drag.** Drag a character up or down. Does the whole column follow, then settle where you let go?
7. **Settings pages.** Open each page (Models, Sources, Usage & cost, Drawer, General). Note anything cut off, overlapping or empty. Try both styles (Settings > Drawer > Character style), in English and in Chinese (Settings > General > App language). The Pixel style now shows Chinese too, in a pixel font: does every character draw, and do long lines wrap in sensible places?
8. **Dark mode.** Switch macOS to dark and back. Do the cards, the Settings window and the menu-bar icon follow?
9. **Awake and asleep.** Open and quit one agent's app (for example Kimi). Does its character wake and fall asleep with it?
10. **Working.** Start a long task in one agent. Does its character change while it works and say a short line when it finishes?
11. **CPU while calm.** (This build runs the character engine compiled, so the number should be far lower than the 27 % of kit g.) With no agent working, open Activity Monitor, find Limen, and let it settle for a minute. Write down its % CPU, whether the Mac is on battery or plugged in, and the Mac's display (built-in or external).
12. **CPU while an agent works.** Start a long task in one agent and write down Limen's % CPU after a minute. Then open Settings > Drawer, set "Frame rate while an agent works" to 60 fps, switch "Save battery" on, and write it down again. (Calm characters always run at 30 fps; there is no 30 fps setting.)
13. **Kimi Work (only if you have the Kimi desktop client).** Start one Kimi Work task. While it runs, does the Kimi character work, and does it say "done" when the task finishes? Then switch the client to manual approval and give it a task that runs a command: while the client asks you to approve, does the Kimi character show a waiting-for-approval state and say so? (If it stays idle through the whole task, say so: the probe in PROBE.md section 7 finds where its data is on your Mac.)
14. **Pixel in Chinese.** Set the app language to 简体中文 with the Pixel style on. Look at the hover card, a speech bubble if one appears, the right-click menu and the tray menu, and the five Settings pages. Is everything Chinese? Does any text look cut off, overlapping, or in a different face from the rest?
15. **Full screen.** Settings > Drawer > "In full screen". With it off (the default), play a video in a browser (Safari or Chrome) and put it into full screen: do the characters go away, and come back when you leave full screen? Switch it on and repeat: do the characters stay on screen over the video, and can you still hover and click them? (Your Mac's screen has a notch. The kit-g build did not see a full-screen window below the notch; this build should.)
16. **Antigravity quota & silent safety** (only if you have Antigravity / `agy` installed). Open Antigravity (or an interactive `agy` session) and hover the Gemini / Claude / GPT cards (or click Refresh in Settings > Sources):
    - **4 quota buckets**: do Gemini (5h & Week) and Claude / GPT (5h & Week) quota bars appear with sensible numbers and reset times?
    - **Silent safety**: confirm **0 macOS Keychain password prompts**, **0 unexpected browser windows or tabs**, and **0 lingering `agy` child processes** (verify via Activity Monitor or `PROBE.md` section 8 after refresh settles).
    - **Lock / wake & offline degradation**: lock the Mac or put it to sleep and wake it, then turn Wi-Fi off and back on. Does Limen stay silent with no popups, keep the previous quota snapshot (with an offline/unavailable caption while disconnected), and recover cleanly after wake/network grace?
17. **Antigravity `/schedule` waiting & wakeup reminders** (only if you have Antigravity / `agy` installed). Start a short `/schedule` timer (for example 1 minute) or recurring cron in an Antigravity session and leave the session idle:
    - **Waiting row**: hover the session's model card (for example Gemini or Claude) while the timer is armed — does the conversation stay listed with a `"Scheduled"` / `"定时等待中"` status instead of disappearing as Idle?
    - **Wakeup bubble**: when the schedule fires and the agent posts its reply, does the character pop **one** clear speech bubble (`"Scheduled check reported back"` / `"定时任务刚发来新汇报"`, with no duplicate popups) and update the hover card row with the relative report age?
    - **Host closed cleanup**: quit Antigravity / `agy` — does the scheduled waiting row clear cleanly with no ghost entry left behind?
18. **Hover card stay-on-hover, local read checkmark & reply preview.** Let one agent finish a turn so it enters "Waiting for your reply":
    - **Move onto card**: hover the character, then move the pointer onto the hover card — does the card stay open without closing, and close ~250ms after you move away? Clicking outside the card's shadow border should pass straight through to windows behind it.
    - **Reply preview expand/collapse**: does the waiting row show a muted 2-line preview of the latest reply (with no secrets/tokens)? Click the preview — does it expand to 4 lines without resetting scroll or widening the card, and stay expanded across 500ms refreshes?
    - **Mark as read (non-invasive)**: click the `□` checkbox on the left of the row — does it turn into a green `✓` and fade out, immediately drop `N need you`, clear the menu-bar "your turn" state, and calm the character right away (without modifying the host agent's own files)? Sending a new message in that conversation should surface it again cleanly.
    - **Privacy toggle**: open Settings > Drawer > Characters and turn off "Show reply preview" — do all previews disappear immediately?
19. **Copy diagnostic.** After the app has run for at least five minutes with your usual agents open: Settings > General > About > Copy diagnostic, and paste it into the report. Its "Where the time goes" lines are the part we need most.

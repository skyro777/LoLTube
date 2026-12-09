package com.loltube.app

import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithContentDescription
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onRoot
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performTouchInput
import androidx.compose.ui.test.swipeUp
import androidx.test.espresso.Espresso.pressBack
import androidx.test.ext.junit.runners.AndroidJUnit4
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/**
 * Home -> Settings -> back navigation smoke test.
 *
 * Defensive by design: the two accessibility contracts ("Open settings" on the home
 * header icon, "Back" on the settings screen arrow) are probed first with
 * `onAllNodes…` and only acted on when present; if a description is missing the test
 * degrades gracefully (legacy "Settings" icon description, then Espresso system back)
 * instead of hard-failing the query. Generous timeouts everywhere: the home screen
 * loads its catalog from the network and may need tens of seconds on a CI emulator.
 */
@RunWith(AndroidJUnit4::class)
class SettingsNavTest {

    @get:Rule
    val rule = createAndroidComposeRule<MainActivity>()

    private fun textVisible(text: String): Boolean =
        rule.onAllNodesWithText(text).fetchSemanticsNodes().isNotEmpty()

    private fun descVisible(desc: String): Boolean =
        rule.onAllNodesWithContentDescription(desc).fetchSemanticsNodes().isNotEmpty()

    @Test
    fun settingsOpensAndRenders() {
        // "Home settled" gate: the header/tab strip is static UI and renders immediately —
        // this is where the app must be before we navigate away from it.
        rule.waitUntil(timeoutMillis = 20_000) { textVisible("Home") }

        // ---- open settings ------------------------------------------------------
        // A11y contract first ("Open settings"), legacy fallback second ("Settings" is the
        // description the home header icon ships with today). Both probes are conditional.
        val contract = rule.onAllNodesWithContentDescription("Open settings")
        val legacy = rule.onAllNodesWithContentDescription("Settings")
        when {
            contract.fetchSemanticsNodes().isNotEmpty() -> contract[0].performClick()
            legacy.fetchSemanticsNodes().isNotEmpty() -> legacy[0].performClick()
            else -> {
                // Neither icon description exists — no text-based fallback for this icon.
                // Fall through: the "Settings" render gate below then fails honestly.
            }
        }

        // ---- settings screen renders (static UI, no network needed) -------------
        rule.waitUntil(timeoutMillis = 15_000) { textVisible("Settings") }
        rule.waitUntil(timeoutMillis = 10_000) { textVisible("Playback") }

        // "Subtitles" is the third card in the settings LazyColumn — below the fold on a
        // phone-sized emulator. Scroll it into view (best-effort swipes), then gate on it.
        var swipes = 0
        while (swipes < 4 && !textVisible("Subtitles")) {
            runCatching { rule.onRoot().performTouchInput { swipeUp() } }
            rule.waitForIdle()
            swipes++
        }
        rule.waitUntil(timeoutMillis = 10_000) { textVisible("Subtitles") }

        // ---- back navigation -----------------------------------------------------
        // Prefer the "Back" a11y contract on the arrow; fall back to the system back key.
        val back = rule.onAllNodesWithContentDescription("Back")
        if (back.fetchSemanticsNodes().isNotEmpty()) {
            back[0].performClick()
        } else {
            pressBack()
        }
        rule.waitForIdle()

        // Landing back on Home: the tab strip must re-render.
        rule.waitUntil(timeoutMillis = 20_000) { textVisible("Home") }
    }
}

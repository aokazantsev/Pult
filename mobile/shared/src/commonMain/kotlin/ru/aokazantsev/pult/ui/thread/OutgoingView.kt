package ru.aokazantsev.pult.ui.thread

import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics
import ru.aokazantsev.pult.designsystem.component.PultCard
import ru.aokazantsev.pult.designsystem.component.PultText
import ru.aokazantsev.pult.designsystem.theme.PultTheme
import ru.aokazantsev.pult.session.PhoneCommand
import ru.aokazantsev.pult.ui.Labels
import ru.aokazantsev.pult.ui.render.UntrustedPlain

@Composable
fun OutgoingView(command: PhoneCommand) {
    PultCard {
        SmallLabel("Вы, с телефона")
        UntrustedPlain(command.text)
        PultText(
            text = Labels.outgoing(command),
            style = PultTheme.typography.labelMedium,
            color = if (command.uncertain) PultTheme.colors.tertiary else PultTheme.colors.onSurfaceVariant,
            modifier = Modifier.semantics { liveRegion = LiveRegionMode.Polite },
        )
    }
}

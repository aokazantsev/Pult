package ru.aokazantsev.pult.ui.thread

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics
import ru.aokazantsev.pult.designsystem.component.PultFilledIconButton
import ru.aokazantsev.pult.designsystem.component.PultSecondaryButton
import ru.aokazantsev.pult.designsystem.component.PultText
import ru.aokazantsev.pult.designsystem.component.PultTextField
import ru.aokazantsev.pult.designsystem.icon.PultIcons
import ru.aokazantsev.pult.designsystem.theme.PultTheme
import ru.aokazantsev.pult.protocol.OutboundMessages
import ru.aokazantsev.pult.protocol.message.ProtocolText
import ru.aokazantsev.pult.session.ThreadInput
import ru.aokazantsev.pult.ui.Labels

@Composable
fun ThreadInputBar(
    input: ThreadInput,
    onEdit: (text: String, seenRevision: Int) -> Unit,
    onSend: (text: String, seenRevision: Int) -> Unit,
    onStop: () -> Unit,
) {
    Column(
        modifier = Modifier.fillMaxWidth().padding(horizontal = PultTheme.spacing.l, vertical = PultTheme.spacing.s),
        verticalArrangement = Arrangement.spacedBy(PultTheme.spacing.s),
    ) {
        input.notes.forEach { note -> InputMessage(Labels.inputNote(note)) }
        if (input.canStop) {
            PultSecondaryButton(
                text = if (input.stopping) "Останавливаем…" else "Остановить",
                onClick = onStop,
                enabled = !input.stopping,
                icon = PultIcons.Stop,
                modifier = Modifier.align(Alignment.End),
            )
        }
        if (input.canSend) MessageField(input, onEdit, onSend)
    }
}

@Composable
private fun MessageField(
    input: ThreadInput,
    onEdit: (text: String, seenRevision: Int) -> Unit,
    onSend: (text: String, seenRevision: Int) -> Unit,
) {
    var text by remember { mutableStateOf(input.draft.text) }
    var revision by remember { mutableIntStateOf(input.draft.revision) }
    LaunchedEffect(input.draft.revision) {
        if (input.draft.revision != revision) {
            text = input.draft.text
            revision = input.draft.revision
        }
    }
    val length = ProtocolText.codePointLength(text)
    val tooLong = length > OutboundMessages.TEXT_LIMIT
    if (tooLong) InputMessage("Слишком длинное сообщение: $length из ${OutboundMessages.TEXT_LIMIT} символов")
    Row(
        horizontalArrangement = Arrangement.spacedBy(PultTheme.spacing.s),
        verticalAlignment = Alignment.Bottom,
    ) {
        PultTextField(
            value = text,
            onValueChange = {
                text = it
                onEdit(it, revision)
            },
            label = "Сообщение агенту",
            singleLine = false,
            maxLines = FIELD_LINES,
            modifier = Modifier.weight(1f),
        )
        PultFilledIconButton(
            icon = PultIcons.Send,
            contentDescription = "Отправить",
            onClick = {
                onSend(text, revision)
                text = ""
            },
            enabled = !tooLong && !ProtocolText.isBlank(text),
            modifier = Modifier.padding(bottom = PultTheme.spacing.xs),
        )
    }
}

@Composable
private fun InputMessage(text: String) {
    PultText(
        text = text,
        style = PultTheme.typography.labelMedium,
        color = PultTheme.colors.error,
        modifier = Modifier.semantics { liveRegion = LiveRegionMode.Polite },
    )
}

private const val FIELD_LINES = 5

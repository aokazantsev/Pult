package ru.aokazantsev.pult.ui.thread

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Modifier
import ru.aokazantsev.pult.designsystem.component.PultCard
import ru.aokazantsev.pult.designsystem.component.PultError
import ru.aokazantsev.pult.designsystem.component.PultLoading
import ru.aokazantsev.pult.designsystem.component.PultScaffold
import ru.aokazantsev.pult.designsystem.component.PultTopBar
import ru.aokazantsev.pult.designsystem.theme.PultTheme
import ru.aokazantsev.pult.render.TextSanitizer
import ru.aokazantsev.pult.session.ThreadInput
import ru.aokazantsev.pult.session.TimelineItem
import ru.aokazantsev.pult.ui.Labels
import ru.aokazantsev.pult.ui.render.UntrustedLine

@Composable
fun ThreadScreen(threadId: String, viewModel: ThreadViewModel, onBack: () -> Unit) {
    val state by viewModel.state.collectAsState()
    val content = state.content
    val row = content.row(threadId)
    val timeline = remember(content.slices[threadId], content.cards[threadId], content.commands[threadId]) { content.timeline(threadId) }
    val listState = rememberLazyListState()
    val follow = remember(listState) {
        {
            val last = listState.layoutInfo.visibleItemsInfo.lastOrNull()?.index ?: -1
            last >= listState.layoutInfo.totalItemsCount - FOLLOW_TOLERANCE
        }
    }
    val banners = row?.let {
        listOfNotNull(Labels.PC_DIALOG.takeIf { _ -> it.info.pcDialog }, Labels.turnNote(it.info.turnNote))
    }.orEmpty()
    val ended = sessionEndText(state.connection)
    val input = remember(content) { ThreadInput.of(content, threadId) }.takeIf { ended == null }
    val firstLoad = rememberSaveable { mutableStateOf(true) }
    val lastIndex by rememberUpdatedState(timeline.lastIndex + if (banners.isEmpty()) 0 else 1)
    val newestSent = (timeline.lastOrNull() as? TimelineItem.Outgoing)?.key
    LaunchedEffect(timeline.size) {
        if (timeline.isNotEmpty() && (firstLoad.value || follow())) listState.scrollToItem(lastIndex)
        firstLoad.value = false
    }
    LaunchedEffect(newestSent) {
        if (newestSent != null) listState.scrollToItem(lastIndex)
    }
    LaunchedEffect(listState) {
        var height = 0
        var atEnd = false
        snapshotFlow { listState.layoutInfo.viewportSize.height to !listState.canScrollForward }.collect { (current, isAtEnd) ->
            if (current < height && atEnd && lastIndex >= 0) listState.scrollToItem(lastIndex, Int.MAX_VALUE)
            atEnd = isAtEnd || (current < height && atEnd)
            height = current
        }
    }
    PultScaffold(
        topBar = {
            PultTopBar(
                title = TextSanitizer.oneLine(row?.info?.title ?: "Тред"),
                subtitle = row?.let { TextSanitizer.oneLine(Labels.threadState(it.info)) },
                onBack = onBack,
            )
        },
        bottomBar = input?.let {
            {
                ThreadInputBar(
                    input = it,
                    onEdit = { text, revision -> viewModel.saveDraft(threadId, text, revision) },
                    onSend = { text, revision -> viewModel.sendToThread(threadId, text, revision) },
                    onStop = { viewModel.stop(threadId) },
                )
            }
        },
    ) { padding ->
        if (ended != null) {
            PultError(message = ended, actionText = "К списку", onAction = onBack, modifier = Modifier.padding(padding))
        } else if (row == null && !content.snapshotApplied) {
            PultLoading(modifier = Modifier.padding(padding))
        } else if (row == null) {
            PultError(message = "Треда больше нет в сессии", actionText = "К списку", onAction = onBack, modifier = Modifier.padding(padding))
        } else {
            LazyColumn(
                state = listState,
                modifier = Modifier.padding(padding),
                contentPadding = PaddingValues(PultTheme.spacing.l),
                verticalArrangement = Arrangement.spacedBy(PultTheme.spacing.m),
            ) {
                if (banners.isNotEmpty()) {
                    item(key = "banners") {
                        PultCard {
                            banners.forEach { UntrustedLine(text = it, maxLines = 3, color = PultTheme.colors.tertiary) }
                        }
                    }
                }
                items(timeline, key = { it.key }) { item ->
                    TimelineItemView(
                        item = item,
                        draft = content.drafts[threadId],
                        agent = row.info.agent,
                        onAllow = viewModel::allow,
                        onDeny = viewModel::deny,
                        onChoose = viewModel::choose,
                        onSendText = viewModel::sendText,
                    )
                }
            }
        }
    }
}

private const val FOLLOW_TOLERANCE = 3

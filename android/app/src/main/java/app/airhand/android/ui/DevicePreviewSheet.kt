package app.airhand.android.ui

import android.graphics.BitmapFactory
import androidx.compose.foundation.Image
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.DevicesOther
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.lifecycle.repeatOnLifecycle
import app.airhand.android.AirhandApp
import app.airhand.android.R
import app.airhand.android.controller.DeviceAvailability
import app.airhand.android.controller.DevicePresence
import app.airhand.android.data.SavedDevice
import kotlinx.coroutines.delay
import java.text.DateFormat
import java.util.Date

fun DeviceAvailability.labelRes(): Int = when (this) {
    DeviceAvailability.Online -> R.string.device_state_online
    DeviceAvailability.Offline -> R.string.device_state_offline
    DeviceAvailability.Unknown -> R.string.device_state_unknown
    DeviceAvailability.Unpaired -> R.string.device_state_unpaired
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun DevicePreviewSheet(device: SavedDevice, onDismiss: () -> Unit, onConnect: () -> Unit, onRepair: () -> Unit) {
    val client = AirhandApp.instance.controller
    val server by client.server.collectAsState()
    val statuses by client.deviceStatuses.collectAsState()
    val previews by client.devicePreviews.collectAsState()
    val presence = statuses[device.code]
    val state = DevicePresence.state(device, presence, server)
    val image = previews[device.code]
    val bitmap = remember(image) { image?.let { BitmapFactory.decodeByteArray(it.png, 0, it.png.size)?.asImageBitmap() } }
    val owner = LocalLifecycleOwner.current
    LaunchedEffect(device.code, state, presence?.preview) {
        if (state == DeviceAvailability.Online && presence?.preview == true) {
            owner.lifecycle.repeatOnLifecycle(Lifecycle.State.STARTED) {
                while (true) { client.requestDevicePreview(device.code); delay(20_000) }
            }
        }
    }
    DisposableEffect(device.code) { onDispose { client.cancelDevicePreview(device.code) } }
    val connected = state == DeviceAvailability.Online
    ModalBottomSheet(onDismissRequest = onDismiss) {
        Column(Modifier.fillMaxWidth().padding(horizontal = 24.dp).padding(bottom = 32.dp), verticalArrangement = Arrangement.spacedBy(14.dp)) {
            Text(device.title(), style = MaterialTheme.typography.titleLarge)
            Text(stringResource(state.labelRes()), color = if (connected) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant)
            Text(stringResource(R.string.device_last_online, if (connected) stringResource(R.string.device_now)
                else presence?.lastSeenMs?.let { DateFormat.getDateTimeInstance().format(Date(it)) } ?: stringResource(R.string.device_no_last_online)),
                style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            Surface(shape = MaterialTheme.shapes.large, color = MaterialTheme.colorScheme.surfaceContainerHighest) {
                Column(Modifier.fillMaxWidth().clickable(enabled = connected, onClick = onConnect).padding(12.dp)) {
                    Box(Modifier.fillMaxWidth().aspectRatio(16f / 9f), contentAlignment = Alignment.Center) {
                        if (bitmap != null && connected) Image(bitmap, stringResource(R.string.device_preview_alt), Modifier.fillMaxSize(), contentScale = ContentScale.Fit)
                        else Column(horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(12.dp)) {
                            Icon(Icons.Outlined.DevicesOther, null, Modifier.size(48.dp))
                            Text(stringResource(if (connected) R.string.device_preview_unavailable else state.labelRes()))
                        }
                    }
                    Text(stringResource(if (connected) R.string.device_preview_connect else R.string.device_connection_disabled), style = MaterialTheme.typography.labelLarge)
                    image?.takeIf { connected }?.let {
                        Text(stringResource(R.string.device_snapshot_at, DateFormat.getTimeInstance().format(Date(it.capturedMs))), style = MaterialTheme.typography.bodySmall)
                    }
                }
            }
            if (state == DeviceAvailability.Unknown) Text(stringResource(R.string.device_unknown_hint), style = MaterialTheme.typography.bodySmall)
            if (state == DeviceAvailability.Unpaired) TextButton(onClick = onRepair) { Text(stringResource(R.string.device_pair_again)) }
        }
    }
}

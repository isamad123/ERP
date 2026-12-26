package expo.modules.erptrail

import android.Manifest
import android.app.ActivityManager
import android.app.AlarmManager
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.location.Location
import android.location.LocationListener
import android.location.LocationManager
import android.os.BatteryManager
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.SystemClock
import android.provider.Settings
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import java.io.File
import java.io.IOException
import java.security.GeneralSecurityException
import java.security.KeyStore
import java.security.ProviderException
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/** AES-256-GCM under a key that never leaves the Android Keystore. It works while the phone is locked: the service records then too. */
internal class KeystoreSealer : Sealer {
  private fun store() = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }

  /** The key's handle, never the key: asking the key store for it again at every line costs as much as the work itself. */
  private var handle: SecretKey? = null

  @Synchronized private fun key(make: Boolean): SecretKey? = handle ?: found(make).also { handle = it }

  private fun found(make: Boolean): SecretKey? {
    (store().getKey(ALIAS, null) as? SecretKey)?.let { return it }
    if (!make) return null
    val spec = KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
      .setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).setKeySize(256).build()
    return KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore").run { init(spec); generateKey() }
  }

  override fun seal(plain: ByteArray): ByteArray {
    val cipher = Cipher.getInstance(MODE).apply { init(Cipher.ENCRYPT_MODE, key(true)) }
    return cipher.iv + cipher.doFinal(plain)
  }

  override fun open(sealed: ByteArray): ByteArray? = try {
    if (sealed.size <= NONCE) null else key(false)?.let { k ->
      Cipher.getInstance(MODE).run { init(Cipher.DECRYPT_MODE, k, GCMParameterSpec(128, sealed, 0, NONCE)); doFinal(sealed, NONCE, sealed.size - NONCE) }
    }
  } catch (e: GeneralSecurityException) {
    null
  } catch (e: ProviderException) {
    null // the key was deleted while this line was being opened
  }

  @Synchronized override fun forget() {
    handle = null
    store().deleteEntry(ALIAS)
  }

  private companion object {
    const val ALIAS = "erp.trail"
    const val MODE = "AES/GCM/NoPadding"
    const val NONCE = 12
  }
}

/** The words of the notification, in the person's language; no time, place or name is ever in them. */
internal data class TrailWords(val channel: String, val title: String, val on: String, val quiet: String)

/** The one recorder of the process: the service and the app's module use it one at a time (`synchronized(Trail)`). */
internal object Trail {
  const val CHANNEL = "erp-trail"
  val PROVIDERS = listOf(LocationManager.GPS_PROVIDER, LocationManager.NETWORK_PROVIDER)
  @Volatile var service: TrailService? = null
  /** Tells the app that something changed; it says nothing else, least of all a position. */
  @Volatile var changed: (() -> Unit)? = null
  var words = TrailWords("", "", "", "")
  private var box: TrailBox? = null

  /** One box for the whole process: it remembers the state. */
  @Synchronized fun box(context: Context): TrailBox = box ?: TrailBox(File(context.applicationContext.noBackupFilesDir, "trail"), KeystoreSealer()).also { box = it }

  fun recorder(context: Context) = TrailRecorder(box(context)) { a, b, c, d -> FloatArray(1).also { Location.distanceBetween(a, b, c, d, it) }[0].toDouble() }

  fun now(context: Context) = Moment(System.currentTimeMillis(), SystemClock.elapsedRealtime(), Settings.Global.getInt(context.contentResolver, Settings.Global.BOOT_COUNT, 0))

  private fun granted(context: Context, permission: String) = context.checkSelfPermission(permission) == PackageManager.PERMISSION_GRANTED

  fun precise(context: Context) = granted(context, Manifest.permission.ACCESS_FINE_LOCATION)

  fun permitted(context: Context) = precise(context) || granted(context, Manifest.permission.ACCESS_COARSE_LOCATION)

  /** Whether the person can see the notification (R-2263): the app's notifications and this kind of them are on. */
  fun visible(context: Context): Boolean {
    val manager = context.getSystemService(NotificationManager::class.java)
    return manager.areNotificationsEnabled() && manager.getNotificationChannel(CHANNEL)?.importance != NotificationManager.IMPORTANCE_NONE
  }

  /** Whether the person has the app before them now; a service that runs already does not count. Android has rules of its own here, with exceptions: a trail starts only in sight, so we ask ourselves. */
  fun onScreen() = ActivityManager.RunningAppProcessInfo().also { ActivityManager.getMyMemoryState(it) }.importance == ActivityManager.RunningAppProcessInfo.IMPORTANCE_FOREGROUND

  fun providers(context: Context): List<String> {
    val manager = context.getSystemService(LocationManager::class.java)
    return PROVIDERS.filter { it in manager.allProviders && manager.isProviderEnabled(it) }
  }
}

/**
 * The foreground service of a work-time trail (slice S1.81e, CR-199 Part B2; R-2260 to R-2267): it listens for positions with Android's own location service while the recorder says that the
 * session is open and nothing keeps it quiet, and shows a notification all that time. It is started by the app while the app is on screen, never by the system (`START_NOT_STICKY`), never at boot,
 * and by no other app (not exported). A position goes from the listener into the sealed file and nowhere else.
 */
class TrailService : Service(), LocationListener {
  private val handler = Handler(Looper.getMainLooper())
  /** The interval and the providers asked for; null while nothing is listened to. */
  private var listening: Pair<Long, List<String>>? = null
  private var running = false
  private var lastTold: Pair<String?, Int>? = null
  private var lastShown: Pair<TrailWords, Boolean>? = null
  private var wakes: Moment? = null
  private val watcher = object : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) = look()
  }

  override fun onBind(intent: Intent?): IBinder? = null

  override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
    if (intent?.action == BEGIN && !running) start()
    wakes = null // the alarm that may have brought us here is used up
    if (!running) stopSelf() else { show(); look() } // an alarm or a swiped notification that reaches a service nobody started ends it again
    return START_NOT_STICKY
  }

  private fun start() {
    if (!Trail.onScreen()) return
    try {
      show()
    } catch (e: RuntimeException) {
      return // Android refuses (the app is not on screen, or the permission is gone): nothing is recorded, and the next opening of the app says so as a gap
    }
    running = true
    Trail.service = this
    val filter = IntentFilter(Intent.ACTION_BATTERY_CHANGED).apply {
      addAction(LocationManager.PROVIDERS_CHANGED_ACTION)
      if (Build.VERSION.SDK_INT >= 28) {
        addAction(NotificationManager.ACTION_APP_BLOCK_STATE_CHANGED)
        addAction(NotificationManager.ACTION_NOTIFICATION_CHANNEL_BLOCK_STATE_CHANGED)
      }
    }
    if (Build.VERSION.SDK_INT >= 33) registerReceiver(watcher, filter, RECEIVER_NOT_EXPORTED) else registerReceiver(watcher, filter)
  }

  /**
   * A full phone or a key store that fails must not close the app under the person's hands (review L3): recording stops, the notification goes, and the next opening of the app says the gap.
   * What was sealed before stays.
   */
  private fun orStop(step: () -> Unit) = try {
    step()
  } catch (e: IOException) {
    stopSelf()
  } catch (e: GeneralSecurityException) {
    stopSelf()
  } catch (e: ProviderException) {
    stopSelf()
  }

  /** Looks at the phone and the clock, and listens, waits or ends. */
  fun look() = orStop(::looking)

  private fun looking() {
    if (!running) return
    val state = synchronized(Trail) {
      val recorder = Trail.recorder(this)
      val now = Trail.now(this)
      if (!Trail.permitted(this)) recorder.lose(now)
      else recorder.notice(when {
        !Trail.visible(this) -> TrailRecorder.STOPPED
        Trail.providers(this).isEmpty() -> TrailRecorder.LOCATION_OFF
        low(recorder.state?.rules?.batteryFloor ?: -1) -> TrailRecorder.BATTERY
        else -> null
      }, now)
      recorder.state
    }
    if (state == null || !state.open) {
      stopSelf()
      return
    }
    listen(state.quiet == null, state.rules.intervalMs)
    if (lastShown != Trail.words to (state.quiet != null)) show()
    wakeAt()
    val told = state.quiet to state.points
    if (told != lastTold) Trail.changed?.invoke()
    lastTold = told
  }

  private fun low(floor: Int): Boolean {
    if (floor < 0) return false
    val battery = registerReceiver(null, IntentFilter(Intent.ACTION_BATTERY_CHANGED)) ?: return false
    val (level, scale) = battery.getIntExtra(BatteryManager.EXTRA_LEVEL, -1) to battery.getIntExtra(BatteryManager.EXTRA_SCALE, 100)
    return level >= 0 && level * 100 < floor * scale && battery.getIntExtra(BatteryManager.EXTRA_PLUGGED, 0) == 0
  }

  private fun listen(wanted: Boolean, intervalMs: Long) {
    val manager = getSystemService(LocationManager::class.java)
    // Also a provider that is off now: it answers as soon as the person switches it on.
    val providers = Trail.PROVIDERS.filter { it in manager.allProviders && (it != LocationManager.GPS_PROVIDER || Trail.precise(this)) }
    val now = if (wanted) intervalMs to providers else null
    if (now == listening) return // else the rules or the precise permission changed while it runs: asked for anew (review N3)
    if (listening != null) manager.removeUpdates(this)
    listening = null
    if (now == null) return
    for (provider in providers) {
      try {
        manager.requestLocationUpdates(provider, intervalMs / 2, 0f, this, Looper.getMainLooper()) // half the interval, so that one that comes a moment early does not cost a whole one
        listening = now
      } catch (e: SecurityException) {
        // the permission went away this moment: the next look ends the session
      }
    }
  }

  override fun onLocationChanged(location: Location) = orStop {
    val mock = if (Build.VERSION.SDK_INT >= 31) location.isMock else @Suppress("DEPRECATION") location.isFromMockProvider
    val accuracy = if (location.hasAccuracy()) location.accuracy.toDouble() else -1.0
    synchronized(Trail) {
      val now = Trail.now(this)
      Trail.recorder(this).fix(now.plus(location.elapsedRealtimeNanos / 1_000_000 - now.elapsed), location.latitude, location.longitude, accuracy, mock)
    }
    looking()
  }

  @Deprecated("Deprecated in Android 10; kept for the older versions the app supports")
  override fun onStatusChanged(provider: String?, status: Int, extras: Bundle?) {}

  override fun onProviderEnabled(provider: String) = look()

  override fun onProviderDisabled(provider: String) = look()

  /** The latest end and the end of a pause also come when nothing else happens; an alarm for a sleeping phone, a timer for one that is awake. */
  private fun wakeAt() {
    val now = Trail.now(this)
    val next = synchronized(Trail) { Trail.recorder(this).next(now) } ?: return
    if (next == wakes) return
    wakes = next
    val wait = now.until(next).coerceAtLeast(0)
    handler.removeCallbacksAndMessages(null)
    handler.postDelayed({ wakes = null; look() }, wait)
    getSystemService(AlarmManager::class.java).setAndAllowWhileIdle(AlarmManager.ELAPSED_REALTIME_WAKEUP, now.elapsed + wait, intent(LOOK))
  }

  private fun intent(action: String): PendingIntent =
    PendingIntent.getService(this, 0, Intent(this, TrailService::class.java).setAction(action), PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)

  private fun show() {
    val words = Trail.words
    getSystemService(NotificationManager::class.java).createNotificationChannel(NotificationChannel(Trail.CHANNEL, words.channel, NotificationManager.IMPORTANCE_LOW))
    val quiet = synchronized(Trail) { Trail.recorder(this).state?.quiet != null }
    val open = packageManager.getLaunchIntentForPackage(packageName)?.let { PendingIntent.getActivity(this, 0, it, PendingIntent.FLAG_IMMUTABLE) }
    val notification = Notification.Builder(this, Trail.CHANNEL).setSmallIcon(android.R.drawable.ic_menu_mylocation).setContentTitle(words.title).setContentText(if (quiet) words.quiet else words.on)
      .setOngoing(true).setOnlyAlertOnce(true).setCategory(Notification.CATEGORY_SERVICE).setContentIntent(open).setDeleteIntent(intent(LOOK)) // swiped away: shown again (R-2263)
      .apply { if (Build.VERSION.SDK_INT >= 31) setForegroundServiceBehavior(Notification.FOREGROUND_SERVICE_IMMEDIATE) }.build()
    if (Build.VERSION.SDK_INT >= 29) startForeground(NUMBER, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_LOCATION) else startForeground(NUMBER, notification)
    lastShown = words to quiet
  }

  override fun onDestroy() {
    if (running) {
      running = false
      Trail.service = null
      listen(false, 0)
      handler.removeCallbacksAndMessages(null)
      getSystemService(AlarmManager::class.java).cancel(intent(LOOK))
      unregisterReceiver(watcher)
      stopForeground(STOP_FOREGROUND_REMOVE)
      Trail.changed?.invoke()
    }
    super.onDestroy()
  }

  companion object {
    const val BEGIN = "begin"
    private const val LOOK = "look"
    private const val NUMBER = 8199
  }
}

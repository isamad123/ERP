package expo.modules.erptrail

import android.app.Activity
import android.app.Instrumentation
import android.app.Notification
import android.app.NotificationManager
import android.content.Context
import android.content.Intent
import android.location.Location
import android.location.LocationManager
import android.location.provider.ProviderProperties
import android.os.Bundle
import android.os.ParcelFileDescriptor
import android.os.SystemClock
import java.io.File

class CheckActivity : Activity()

/**
 * The trail service on a real Android (slice S1.81e; CR-199, R-2260 to R-2269): what no JVM test can show. It records with the app on screen and after it left the screen, shows its notification all
 * that time, keeps nothing readable, falls quiet when location is switched off or the person pauses, ends by itself at the latest end, does not start from the background, and leaves nothing.
 */
class TrailDeviceCheck : Instrumentation() {
  private val app: Context get() = targetContext
  private val locations by lazy { app.getSystemService(LocationManager::class.java) }
  private val folder by lazy { File(app.noBackupFilesDir, "trail") }
  private var north = 0.0

  override fun onCreate(arguments: Bundle?) {
    super.onCreate(arguments)
    start()
  }

  override fun onStart() {
    val report = Bundle()
    var code = Activity.RESULT_OK
    try {
      run(report)
    } catch (e: Throwable) {
      code = Activity.RESULT_CANCELED
      report.putString("stream", "\nFAILED: ${e.message}\n${e.stackTraceToString()}")
    }
    finish(code, report)
  }

  private fun say(text: String) = sendStatus(0, Bundle().apply { putString("stream", "\n$text") })

  private fun shell(command: String): String = ParcelFileDescriptor.AutoCloseInputStream(uiAutomation.executeShellCommand(command)).bufferedReader().readText()

  private fun until(what: String, seconds: Int = 60, holds: () -> Boolean) {
    val end = SystemClock.elapsedRealtime() + seconds * 1000L
    while (!holds()) {
      check(SystemClock.elapsedRealtime() < end) { "$what: not within $seconds seconds; state ${state()}, held ${held()}, service ${Trail.service != null}" }
      Thread.sleep(200)
    }
    say("ok: $what")
  }

  private fun state() = synchronized(Trail) { Trail.box(app).state() }
  private fun held() = synchronized(Trail) { Trail.box(app).held() }
  /** As the app's module reads them: taken under the lock, opened without it. */
  private fun records() = synchronized(Trail) { Trail.box(app).oldest(1000) }.map { TrailBox.read(Trail.box(app).open(it)!!, Trail.now(app))!! }
  private fun points() = records().filter { "latitude" in it }
  private fun gaps() = records().mapNotNull { it["kind"] as String? }

  private fun shown(): Notification? = app.getSystemService(NotificationManager::class.java).activeNotifications.map { it.notification }.firstOrNull { it.channelId == Trail.CHANNEL }

  /** The phone moves sixty metres. */
  private fun walk() {
    north += 60.0 / 111_320
    locations.setTestProviderLocation(LocationManager.GPS_PROVIDER, Location(LocationManager.GPS_PROVIDER).apply {
      latitude = 24.861234 + north; longitude = 67.012345; accuracy = 6f; time = System.currentTimeMillis(); elapsedRealtimeNanos = SystemClock.elapsedRealtimeNanos()
    })
  }

  private fun walkUntil(what: String, seconds: Int = 60, holds: () -> Boolean) = until(what, seconds) { walk(); Thread.sleep(500); holds() }

  private fun begin(session: String, remainingMs: Long, pauseMs: Long = 60_000) {
    val open = synchronized(Trail) {
      Trail.words = TrailWords("Trail", "My work trail", "Your way is recorded until you check out.", "Nothing is recorded at the moment.")
      val recorder = Trail.recorder(app)
      recorder.begin(TrailRules(session, 2_000, 20.0, 100.0, 1000, -1, pauseMs, 5), remainingMs, 0, "2026-12-28", Trail.now(app), Trail.service != null, Trail.permitted(app))
      recorder.state?.open == true
    }
    check(open) { "the recorder did not open" }
    runOnMainSync {
      if (Trail.service != null) Trail.service!!.look()
      else try { app.startService(Intent(app, TrailService::class.java).setAction(TrailService.BEGIN)) } catch (e: IllegalStateException) { say("not started: ${e.javaClass.simpleName}") }
    }
  }

  private fun rest(kind: String?) = synchronized(Trail) { if (kind == null) Trail.recorder(app).goOn(Trail.now(app)) else check(Trail.recorder(app).rest(kind, Trail.now(app))) }.also { look() }
  private fun look() = runOnMainSync { Trail.service?.look() }

  private fun run(report: Bundle) {
    locations.addTestProvider(LocationManager.GPS_PROVIDER, ProviderProperties.Builder().setHasAltitudeSupport(true).setAccuracy(ProviderProperties.ACCURACY_FINE).build())
    locations.setTestProviderEnabled(LocationManager.GPS_PROVIDER, true)
    val activity = startActivitySync(Intent(app, CheckActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))

    // R-2278: a phone that cannot write must not lose the app: a file stands where the folder should be.
    begin("s0", 3_600_000)
    walkUntil("a first position is recorded") { points().isNotEmpty() }
    val aside = File(app.noBackupFilesDir, "aside")
    check(folder.renameTo(aside) && folder.createNewFile())
    walkUntil("a phone that cannot write stops recording, takes the notification away and keeps the app alive") { Trail.service == null && shown() == null }
    check(folder.delete() && aside.renameTo(folder) && points().isNotEmpty()) { "what was recorded before is gone" }
    synchronized(Trail) { Trail.box(app).erase() }

    begin("s1", 3_600_000)
    until("the service runs") { Trail.service != null }
    until("its notification is shown, standing and of a foreground service") { shown()?.let { it.flags and Notification.FLAG_FOREGROUND_SERVICE != 0 && it.flags and Notification.FLAG_ONGOING_EVENT != 0 } == true }
    check(shown()!!.extras.getCharSequence(Notification.EXTRA_TEXT) == "Your way is recorded until you check out.")
    walkUntil("positions are recorded") { points().size >= 3 }

    val files = folder.listFiles()!!
    check(files.isNotEmpty() && files.none { Regex("24\\.8|67\\.0|s1").containsMatchIn(it.readText()) }) { "a file can be read" }
    say("ok: nothing in ${files.map { it.name }.sorted()} can be read")

    runOnMainSync { activity.finish() }
    shell("input keyevent KEYCODE_HOME")
    Thread.sleep(3000)
    val before = points().size
    walkUntil("it goes on after the app has left the screen, without background permission") { points().size >= before + 3 }

    rest("pause")
    val paused = points().size
    repeat(8) { walk(); Thread.sleep(500) }
    check(points().size == paused) { "a position was kept in a pause" }
    check(shown()!!.extras.getCharSequence(Notification.EXTRA_TEXT) == "Nothing is recorded at the moment.") { "the notification does not say that nothing is recorded" }
    rest(null)
    walkUntil("a pause keeps nothing, the notification says so, and it goes on afterwards") { points().size > paused }

    locations.setTestProviderEnabled(LocationManager.GPS_PROVIDER, false)
    shell("cmd location set-location-enabled false")
    until("location switched off is noticed") { state()?.quiet == TrailRecorder.LOCATION_OFF }
    shell("cmd location set-location-enabled true")
    locations.setTestProviderEnabled(LocationManager.GPS_PROVIDER, true)
    until("location switched on is noticed") { state()?.quiet == null }
    val back = points().size
    walkUntil("and recording goes on") { points().size > back }
    check(gaps().containsAll(listOf("pause", "location_off"))) { "gaps ${gaps()}" }

    begin("s1", 4_000)
    until("the latest end stops the service by itself and takes the notification away", 90) { Trail.service == null && shown() == null && state()?.open == false }
    val ended = held()
    repeat(4) { walk(); Thread.sleep(300) }
    check(held() == ended) { "something was kept after the end" }

    begin("s2", 3_600_000) // the app is not on the screen now
    Thread.sleep(4000)
    walk()
    check(Trail.service == null && shown() == null) { "the service started from the background" }
    say("ok: it does not start while the app is not on the screen")

    synchronized(Trail) { Trail.box(app).erase() }
    check(!folder.exists() && KeystoreSealer().open(ByteArray(64)) == null)
    say("ok: nothing is left after the erase")
    locations.removeTestProvider(LocationManager.GPS_PROVIDER)
    report.putString("stream", "\ntrail device check: passed on Android ${android.os.Build.VERSION.RELEASE}")
  }
}

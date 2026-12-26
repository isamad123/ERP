package expo.modules.erptrail

import android.content.Context
import android.content.Intent
import expo.modules.kotlin.functions.Queues
import expo.modules.kotlin.modules.Module
import expo.modules.kotlin.modules.ModuleDefinition
import java.time.LocalDate

/**
 * What the app may ask of the trail service (slice S1.81e, CR-199 Part B2). `begin` takes the server's words (a session that is open for this phone) and is the only way to start; everything
 * else stops, reads or erases. The event `onTrail` says only that something changed.
 */
class ErpTrailModule : Module() {
  private val context: Context get() = checkNotNull(appContext.reactContext) { "no context" }

  override fun definition() = ModuleDefinition {
    Name("ErpTrail")
    Events("onTrail")

    OnCreate { Trail.changed = { sendEvent("onTrail", emptyMap<String, Any>()) } }
    OnDestroy { Trail.changed = null }

    Function("status") {
      synchronized(Trail) {
        val now = Trail.now(context)
        val state = Trail.box(context).state()
        mapOf(
          "session" to state?.rules?.session, "open" to (state?.open == true), "running" to (Trail.service != null), "quiet" to state?.quiet,
          "since" to state?.since?.onClockOf(now)?.toDouble(), "pauses" to (state?.pauses ?: 0), "held" to Trail.box(context).held(),
          "visible" to Trail.visible(context), "permitted" to Trail.permitted(context), "precise" to Trail.precise(context),
        )
      }
    }

    AsyncFunction("begin") { c: Map<String, Any?> ->
      fun number(name: String) = (c[name] as? Number)?.toDouble() ?: 0.0
      fun text(name: String) = c[name] as? String ?: ""
      val rules = TrailRules(
        text("session"), number("intervalMs").toLong(), number("movementM"), number("ceilingM"), number("maxPoints").toInt(), (c["batteryFloor"] as? Number)?.toInt() ?: -1,
        number("pauseMs").toLong(), number("pausesPerDay").toInt(),
      )
      require(rules.session.isNotEmpty() && '|' !in rules.session && rules.intervalMs > 0) { "a session and its interval are needed" }
      Trail.words = TrailWords(text("channel"), text("title"), text("on"), text("quiet"))
      val open = synchronized(Trail) {
        val recorder = Trail.recorder(context)
        recorder.begin(rules, number("remainingMs").toLong(), number("agoMs").toLong(), LocalDate.now().toString(), Trail.now(context), Trail.service != null, Trail.permitted(context))
        recorder.state?.open == true
      }
      val service = Trail.service
      if (service != null) service.look()
      else if (open) {
        try {
          context.startService(Intent(context, TrailService::class.java).setAction(TrailService.BEGIN))
        } catch (e: IllegalStateException) {
          // the app is not on screen: it is asked again when it is (R-2260)
        }
      }
    }.runOnQueue(Queues.MAIN)

    /** `pause` or `break` of the person; null: they go on. False when a pause is not allowed. */
    AsyncFunction("rest") { kind: String? ->
      val done = synchronized(Trail) {
        val recorder = Trail.recorder(context)
        if (kind == null) { recorder.goOn(Trail.now(context)); true } else recorder.rest(kind, Trail.now(context))
      }
      Trail.service?.look()
      done
    }.runOnQueue(Queues.MAIN)

    AsyncFunction("finish") {
      try {
        synchronized(Trail) { Trail.recorder(context).finish(Trail.now(context), Trail.service != null) }
        Trail.service?.look()
      } catch (e: Exception) {
        context.stopService(Intent(context, TrailService::class.java)) // a full phone cannot write the end down; it stops all the same
      }
      Unit
    }.runOnQueue(Queues.MAIN)

    /** The oldest records, still held; a record that cannot be read is null, and counts. */
    AsyncFunction("first") { count: Int ->
      val box = Trail.box(context)
      val sealed = synchronized(Trail) { box.oldest(count) }
      val now = Trail.now(context)
      sealed.map { line -> box.open(line)?.let { TrailBox.read(it, now) } } // opened without the lock: the service on the main thread never waits for a whole batch
    }

    AsyncFunction("drop") { count: Int -> synchronized(Trail) { Trail.box(context).drop(count) } }

    /** Nothing of the person is left: the service ends, the key and the files go. Rejects when a file is still there. */
    AsyncFunction("erase") {
      context.stopService(Intent(context, TrailService::class.java))
      synchronized(Trail) { Trail.box(context).erase() }
    }.runOnQueue(Queues.MAIN)
  }
}

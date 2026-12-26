package expo.modules.erptrail

import java.io.File
import java.util.Base64

/**
 * The rules of the phone's part of a work-time trail (slice S1.81e, CR-199 Part B2; R-2264 to R-2268). Nothing of Android is in this file, so every rule is tested on the JVM (`checks/`).
 * The phone decides nothing: a session comes from the server, and the server judges every point again. What is decided here is only what the phone must NOT keep.
 */

/** A moment on the phone's clocks: the one a person can set (`wall`), the one that only runs (`elapsed`, since the start of the phone) and which start of the phone it was. */
data class Moment(val wall: Long, val elapsed: Long, val boot: Int) {
  /** Milliseconds from here to [later]; by the running clock while the phone was not restarted, so a clock that was set changes nothing. */
  fun until(later: Moment): Long = if (boot == later.boot) later.elapsed - elapsed else later.wall - wall

  /** This moment as the phone's clock would have said it, had it always stood as it does [now]. */
  fun onClockOf(now: Moment): Long = if (boot == now.boot) now.wall - (now.elapsed - elapsed) else wall

  fun plus(ms: Long) = Moment(wall + ms, elapsed + ms, boot)
}

/** The rules of a running session as the server gave them (`GET /api/hrm/trails/my`). `batteryFloor` below 0: none. `pauseMs` 0: no pause allowed. */
data class TrailRules(
  val session: String, val intervalMs: Long, val movementM: Double, val ceilingM: Double, val maxPoints: Int, val batteryFloor: Int, val pauseMs: Long, val pausesPerDay: Int,
)

data class TrailState(
  val rules: TrailRules,
  /** The latest end the server gave. */
  val end: Moment,
  /** Until when recording is known to have worked: the start, or the last position that was accurate enough. */
  val heard: Moment,
  val day: String,
  val open: Boolean = true,
  /** The last position kept, only to leave out one that is too soon or too near; dropped when the session ends. */
  val kept: Moment? = null, val latitude: Double = 0.0, val longitude: Double = 0.0,
  /** Points and pauses of the day. */
  val points: Int = 0, val pauses: Int = 0,
  /** Why nothing is listened to now, and since when; null while recording. */
  val quiet: String? = null, val since: Moment? = null,
)

/** Turns bytes into bytes nobody without the key can read, and back; null when that is not possible (the key is gone, or the text was changed). */
interface Sealer {
  fun seal(plain: ByteArray): ByteArray
  fun open(sealed: ByteArray): ByteArray?
  fun forget()
}

/** What the phone holds between a fix and the moment the app takes it over: one sealed line per point or gap, and the sealed state. Nothing in either file can be read without the key. */
class TrailBox(private val folder: File, private val sealer: Sealer) {
  private val records get() = File(folder, "records")
  private val stateFile get() = File(folder, "state")

  /** The state as last read or written: every fix asks for it several times, and the key store of a phone is slow. */
  private var known: TrailState? = null

  fun state(): TrailState? = known ?: try {
    if (stateFile.exists()) open(stateFile.readText())?.let { stateOf(it) } else null
  } catch (e: Exception) {
    null
  }.also { known = it }

  fun put(state: TrailState) {
    folder.mkdirs()
    val next = File(folder, "state.next")
    next.writeText(seal(textOf(state)))
    if (!next.renameTo(stateFile)) {
      stateFile.delete()
      next.renameTo(stateFile)
    }
    known = state
  }

  fun add(record: String) {
    folder.mkdirs()
    records.appendText(seal(record) + "\n")
  }

  private fun lines(): List<String> = if (records.exists()) records.readLines().filter { it.isNotEmpty() } else emptyList()

  fun held(): Int = lines().size

  /** The oldest [count] records, still held and still sealed: they are opened with [open] without holding up the service, which may want to write the next one. */
  fun oldest(count: Int): List<String> = lines().take(count)

  /** The oldest [count] records, still held; null for a line that cannot be read. */
  fun first(count: Int): List<String?> = oldest(count).map { open(it) }

  /** The app has the oldest [count] records in its own encrypted store now. */
  fun drop(count: Int) {
    val left = lines().drop(count)
    if (left.isEmpty()) {
      records.delete()
      return
    }
    val next = File(folder, "records.next")
    next.writeText(left.joinToString("\n", postfix = "\n"))
    if (!next.renameTo(records)) {
      records.delete()
      next.renameTo(records)
    }
  }

  /** Everything goes: the key first, so what cannot be deleted cannot be read either. Fails loudly when a file is still there. */
  fun erase() {
    known = null
    sealer.forget()
    for (file in folder.listFiles().orEmpty()) file.delete()
    folder.delete()
    check(!folder.exists()) { "the trail folder could not be deleted" }
  }

  private fun seal(text: String): String = Base64.getEncoder().encodeToString(sealer.seal(text.toByteArray()))

  /** What a sealed line says; null when it cannot be read. */
  fun open(line: String): String? = try {
    sealer.open(Base64.getDecoder().decode(line))?.let { String(it) }
  } catch (e: IllegalArgumentException) {
    null // a line cut short when the phone died
  }

  private fun textOf(m: Moment?): String = if (m == null) "" else "${m.wall},${m.elapsed},${m.boot}"

  private fun momentOf(text: String): Moment? = if (text.isEmpty()) null else text.split(',').let { Moment(it[0].toLong(), it[1].toLong(), it[2].toInt()) }

  private fun textOf(s: TrailState): String = with(s.rules) {
    listOf(session, intervalMs, movementM, ceilingM, maxPoints, batteryFloor, pauseMs, pausesPerDay, textOf(s.end), textOf(s.heard), s.day, s.open, textOf(s.kept), s.latitude, s.longitude,
      s.points, s.pauses, s.quiet ?: "", textOf(s.since)).joinToString("|")
  }

  private fun stateOf(text: String): TrailState {
    val f = text.split('|')
    return TrailState(TrailRules(f[0], f[1].toLong(), f[2].toDouble(), f[3].toDouble(), f[4].toInt(), f[5].toInt(), f[6].toLong(), f[7].toInt()), momentOf(f[8])!!, momentOf(f[9])!!, f[10],
      f[11].toBoolean(), momentOf(f[12]), f[13].toDouble(), f[14].toDouble(), f[15].toInt(), f[16].toInt(), f[17].ifEmpty { null }, momentOf(f[18]))
  }

  companion object {
    fun point(session: String, at: Moment, latitude: Double, longitude: Double, accuracyM: Double, mock: Boolean) =
      "p|$session|${at.wall},${at.elapsed},${at.boot}|$latitude|$longitude|$accuracyM|$mock"

    fun gap(session: String, kind: String, from: Moment, to: Moment) = "g|$session|${from.wall},${from.elapsed},${from.boot}|$kind|${to.wall},${to.elapsed},${to.boot}"

    /** A record as the app sends it, its times on the phone's clock as it stands [now] (the server takes out that clock's difference). */
    fun read(record: String, now: Moment): Map<String, Any>? = try {
      val f = record.split('|')
      val at = f[2].split(',').let { Moment(it[0].toLong(), it[1].toLong(), it[2].toInt()) }.onClockOf(now)
      if (f[0] == "p") {
        mapOf("session" to f[1], "at" to at.toDouble(), "latitude" to f[3].toDouble(), "longitude" to f[4].toDouble(), "accuracyM" to f[5].toDouble(), "mock" to f[6].toBoolean())
      } else {
        val to = f[4].split(',').let { Moment(it[0].toLong(), it[1].toLong(), it[2].toInt()) }.onClockOf(now)
        mapOf("session" to f[1], "at" to at.toDouble(), "kind" to f[3], "to" to maxOf(at, to).toDouble())
      }
    } catch (e: Exception) {
      null
    }
  }
}

/** The person's own reasons not to be recorded; nothing the phone notices takes their place. */
private val OWN = setOf(TrailRecorder.PAUSE, TrailRecorder.BREAK)

class TrailRecorder(private val box: TrailBox, private val distanceM: (Double, Double, Double, Double) -> Double) {
  val state: TrailState? get() = box.state()

  private fun gap(s: TrailState, kind: String, from: Moment, to: Moment) {
    if (from.until(to) > 0) box.add(TrailBox.gap(s.rules.session, kind, from, to))
  }

  /** How long without a position counts as "no signal": three intervals (R-2267). */
  private fun silent(s: TrailState, now: Moment): Boolean = s.heard.until(now) > 3 * s.rules.intervalMs

  /** Why nothing could be heard while the service was not running. */
  private fun missed(s: TrailState, now: Moment) = if (s.heard.boot != now.boot) DEVICE_OFF else STOPPED

  private fun over(s: TrailState, now: Moment): Boolean = s.end.until(now) >= 0

  /** Ends whatever kept the phone quiet and writes it down; a break is written nowhere, the server knows it from the punches. */
  private fun wake(s: TrailState, now: Moment, rest: String = STOPPED): TrailState {
    val (kind, since) = (s.quiet ?: return s) to s.since!!
    if (kind == PAUSE) {
      val latest = since.plus(s.rules.pauseMs)
      val late = latest.until(now) > 0
      gap(s, PAUSE, since, if (late) latest else now)
      if (late) gap(s, rest, latest, now) // the phone came back to it later than the pause was allowed to last
    } else if (kind != BREAK) {
      gap(s, kind, since, now)
    }
    return s.copy(quiet = null, since = null, heard = now)
  }

  /**
   * The server says a session is open for this phone. [agoMs]: how long ago it began. [live]: the service has been running all along, so the server's words only bring the rules and the end
   * up to date. Otherwise the time since the phone last heard a position is a gap: the phone was restarted, the permission was gone or the app was stopped.
   */
  fun begin(rules: TrailRules, remainingMs: Long, agoMs: Long, day: String, now: Moment, live: Boolean, permitted: Boolean) {
    if (remainingMs <= 0) return finish(now, live)
    val before = state
    val end = now.plus(remainingMs)
    var s: TrailState
    if (before != null && before.rules.session == rules.session) {
      s = before.copy(rules = rules, end = end, open = true)
      if (!live || !before.open) {
        // The app was stopped, the phone restarted, or the phone had ended the session itself (a check-out the server then refused).
        val cause = missed(before, now)
        if (s.quiet == null) {
          if (permitted) {
            gap(s, cause, s.heard, now)
            s = s.copy(heard = now)
          }
        } else if (s.quiet !in OWN) {
          s = wake(s, now, cause) // the person's own pause or break goes on: opening the app does not end it
        }
      }
    } else {
      if (before != null) finish(now, live)
      val sameDay = before?.day == day
      s = TrailState(rules, end, now.plus(-agoMs), day, points = if (sameDay) before.points else 0, pauses = if (sameDay) before.pauses else 0)
      if (agoMs > rules.intervalMs) {
        gap(s, STOPPED, s.heard, now) // the check-in was a while ago: the phone could not start then
        s = s.copy(heard = now)
      }
    }
    box.put(s)
    if (!permitted) lose(now)
    tick(now)
  }

  /** The phone's permission is gone: the session is over from the last moment recording worked (R-1937). */
  fun lose(now: Moment) {
    var s = state ?: return
    if (!s.open) return
    if (s.quiet != null && s.quiet != BREAK) s = wake(s, now)
    box.add(TrailBox.gap(s.rules.session, PERMISSION_OFF, s.heard, now))
    box.put(closed(s))
  }

  private fun closed(s: TrailState) = s.copy(open = false, quiet = null, since = null, kept = null, latitude = 0.0, longitude = 0.0)

  /** What time alone changes: the latest end is reached, or a pause has lasted as long as it may. */
  fun tick(now: Moment) {
    val s = state ?: return
    if (!s.open) return
    if (over(s, now)) finish(s.end)
    else if (s.quiet == PAUSE && s.since!!.until(now) >= s.rules.pauseMs) box.put(wake(s, now))
  }

  /** A position the phone gave at [at]. Kept only when the rules ask for it (R-2268). */
  fun fix(at: Moment, latitude: Double, longitude: Double, accuracyM: Double, mock: Boolean) {
    tick(at)
    var s = state ?: return
    if (!s.open || s.quiet != null || s.heard.until(at) < 0 || accuracyM < 0 || accuracyM > s.rules.ceilingM) return
    if (silent(s, at)) gap(s, NO_SIGNAL, s.heard, at)
    s = s.copy(heard = at)
    val kept = s.kept
    val wanted = s.points < s.rules.maxPoints &&
      (kept == null || (kept.until(at) >= s.rules.intervalMs && distanceM(s.latitude, s.longitude, latitude, longitude) >= s.rules.movementM))
    if (wanted) {
      box.add(TrailBox.point(s.rules.session, at, latitude, longitude, accuracyM, mock))
      s = s.copy(kept = at, latitude = latitude, longitude = longitude, points = s.points + 1)
    }
    box.put(s)
  }

  private fun hush(s: TrailState, kind: String, now: Moment): TrailState {
    var next = s
    if (s.quiet != null) next = wake(s, now) else if (silent(s, now)) gap(s, NO_SIGNAL, s.heard, now)
    return next.copy(quiet = kind, since = now)
  }

  /** The person pauses, or tapped a break. False when a pause is not allowed (any more) or nothing is recorded. */
  fun rest(kind: String, now: Moment): Boolean {
    tick(now)
    val s = state ?: return false
    if (!s.open || kind !in OWN) return false
    if (s.quiet == kind) return true
    if (kind == PAUSE && (s.rules.pauseMs <= 0 || s.pauses >= s.rules.pausesPerDay || s.quiet == BREAK)) return false
    box.put(hush(s, kind, now).let { if (kind == PAUSE) it.copy(pauses = it.pauses + 1) else it })
    return true
  }

  /** The person goes on after a pause or a break. */
  fun goOn(now: Moment) {
    tick(now)
    val s = state ?: return
    if (s.open && s.quiet in OWN) box.put(wake(s, now))
  }

  /** What the phone itself notices: location off, a low battery, no visible notification; null when everything is in order. A pause or break of the person stays what it is. */
  fun notice(kind: String?, now: Moment) {
    tick(now)
    val s = state ?: return
    if (!s.open || s.quiet in OWN || s.quiet == kind) return
    box.put(if (kind == null) wake(s, now) else hush(s, kind, now))
  }

  /** The session is over for this phone, at its latest end at the most. [live]: the service has been running until now; otherwise the time since it was last heard is a gap. */
  fun finish(now: Moment, live: Boolean = true) {
    val s = state ?: return
    if (!s.open) return
    val at = if (over(s, now)) s.end else now
    if (s.quiet != null) wake(s, at)
    else if (!live) gap(s, missed(s, now), s.heard, at)
    else if (silent(s, at)) gap(s, NO_SIGNAL, s.heard, at)
    box.put(closed(s).copy(heard = at))
  }

  /** When time alone will change something next: the latest end, or the end of a pause. */
  fun next(now: Moment): Moment? {
    val s = state?.takeIf { it.open } ?: return null
    val pause = if (s.quiet == PAUSE) s.since!!.plus(s.rules.pauseMs) else null
    return if (pause != null && now.until(pause) < now.until(s.end)) pause else s.end
  }

  companion object {
    const val PAUSE = "pause"
    const val BREAK = "break"
    const val NO_SIGNAL = "no_signal"
    const val PERMISSION_OFF = "permission_off"
    const val LOCATION_OFF = "location_off"
    const val BATTERY = "battery"
    const val DEVICE_OFF = "device_off"
    const val STOPPED = "app_stopped"
  }
}

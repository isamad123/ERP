package expo.modules.erptrail

import java.io.File
import java.nio.file.Files
import kotlin.math.abs
import kotlin.math.cos
import kotlin.math.hypot
import kotlin.random.Random

// The rules of TrailRecorder.kt, one case each (slice S1.81e; CR-199, R-2264 to R-2269; FR-HRM-ATT-72, FR-HRM-PRV-02). Times are minutes after the check-in.

private const val MIN = 60_000L

/** Not a real cipher: turns every byte round, so a readable text in a file is found; without the key nothing opens. */
private class TestSealer : Sealer {
  var key = true
  var opened = 0
  var broken = false
  override fun seal(plain: ByteArray): ByteArray { if (broken) throw java.io.IOException("full"); key = true; return ByteArray(plain.size) { (plain[it].toInt() xor 0x5A).toByte() } }
  override fun open(sealed: ByteArray): ByteArray? { opened++; return if (key) ByteArray(sealed.size) { (sealed[it].toInt() xor 0x5A).toByte() } else null }
  override fun forget() { key = false }
}

private class Phone(rules: (TrailRules) -> TrailRules = { it }) {
  val folder: File = Files.createTempDirectory("trail").toFile().also { it.delete() }
  val sealer = TestSealer()
  val box = TrailBox(folder, sealer)
  val recorder get() = TrailRecorder(TrailBox(folder, sealer)) { a, b, c, d -> hypot((c - a) * 111_320, (d - b) * 111_320 * cos(Math.toRadians(a))) } // a new one each time: nothing is remembered but the files
  val rules = rules(TrailRules("s1", 5 * MIN, 20.0, 100.0, 60, 15, 30 * MIN, 2))
  var boot = 1
  var bootedAt = 0L
  var clockOff = 0L

  fun at(minute: Number): Moment { val ms = (minute.toDouble() * MIN).toLong(); return Moment(1_800_000_000_000 + ms + clockOff, 9_000_000 + ms - bootedAt, boot) }
  fun begin(minute: Number, end: Number = 600, ago: Number = 0, live: Boolean = false, permitted: Boolean = true, session: String = "s1", day: String = "d1") =
    recorder.begin(rules.copy(session = session), ((end.toDouble() - minute.toDouble()) * MIN).toLong(), (ago.toDouble() * MIN).toLong(), day, at(minute), live, permitted)
  /** A position [north] metres north of the start. */
  fun fix(minute: Number, north: Number, accuracy: Double = 10.0) = recorder.fix(at(minute), 24.86 + north.toDouble() / 111_320, 67.0, accuracy, false)
  fun records(minute: Number) = box.first(10_000).map { TrailBox.read(it!!, at(minute))!! }
  private fun minutes(value: Any?, minute: Number) = ((value as Double) - at(0).wall) / MIN
  fun points(minute: Number = 1000) = records(minute).filter { "latitude" in it }.map { minutes(it["at"], minute) }
  fun gaps(minute: Number = 1000) = records(minute).filter { "kind" in it }.map { Triple(it["kind"] as String, minutes(it["at"], minute), minutes(it["to"], minute)) }
}

private var passed = 0

private fun case(name: String, body: () -> Unit) {
  try { body() } catch (e: Throwable) { System.err.println("FAILED $name: ${e.message}"); throw e }
  passed++
}

private fun <T> same(expected: T, found: T) = check(expected == found) { "expected $expected, found $found" }

fun main() {
  case("R_2268_keeps_nothing_sooner_nearer_or_less_accurate_than_the_rules_nor_beyond_the_days_number") {
    val p = Phone { it.copy(maxPoints = 4) }
    p.begin(0)
    p.fix(1, 0)
    p.fix(4, 200) // too soon
    p.fix(6, 10) // too near
    p.fix(7, 300, accuracy = 101.0)
    p.fix(8, 300, accuracy = -1.0) // the phone does not know how accurate
    p.fix(9, 200)
    p.fix(14, 400)
    p.fix(19, 600)
    p.fix(24, 800) // the fifth of a day that allows four
    same(listOf(1.0, 9.0, 14.0, 19.0), p.points())
    same(emptyList(), p.gaps())
  }

  case("R_2264_after_the_latest_end_nothing_is_kept_whatever_the_clock_says") {
    for (off in listOf(-600 * MIN, 0L, 600 * MIN)) {
      val p = Phone()
      p.begin(0, end = 20)
      p.fix(5, 0)
      p.clockOff = off
      p.fix(12, 100)
      p.fix(20, 200)
      p.fix(26, 300)
      same(2, p.box.held())
      same(false, p.recorder.state!!.open)
      same(null, p.recorder.next(p.at(26)))
    }
  }

  case("R_2264_a_clock_that_was_set_moves_every_time_with_it_so_the_server_takes_out_one_difference") {
    val p = Phone()
    p.begin(0)
    p.fix(5, 0)
    p.clockOff = -90 * MIN
    p.fix(11, 100)
    val times = p.records(12).map { (it["at"] as Double).toLong() - p.at(0).wall } // both on the clock as it stands now
    same(listOf(5 * MIN, 11 * MIN), times)
  }

  case("R_2267_no_signal_after_three_intervals_without_an_accurate_position_and_standing_still_is_no_gap") {
    val p = Phone()
    p.begin(0)
    p.fix(5, 0)
    for (m in 10..60 step 5) p.fix(m, 5) // at the desk
    same(emptyList(), p.gaps())
    p.fix(70, 300, accuracy = 900.0)
    p.fix(80, 300)
    same(listOf(Triple("no_signal", 60.0, 80.0)), p.gaps())
    same(listOf(5.0, 80.0), p.points())
    p.recorder.finish(p.at(100))
    same(Triple("no_signal", 80.0, 100.0), p.gaps().last())
  }

  case("R_2266_a_pause_keeps_nothing_ends_by_itself_and_its_number_is_kept") {
    val p = Phone()
    p.begin(0)
    p.fix(1, 0)
    same(true, p.recorder.rest("pause", p.at(10)))
    same(p.at(40), p.recorder.next(p.at(12)))
    p.fix(15, 500)
    p.recorder.goOn(p.at(20))
    p.fix(21, 600)
    same(true, p.recorder.rest("pause", p.at(30)))
    p.recorder.tick(p.at(60)) // thirty minutes are the most
    p.fix(61, 900)
    same(false, p.recorder.rest("pause", p.at(70)))
    same(listOf(1.0, 21.0, 61.0), p.points())
    same(listOf(Triple("pause", 10.0, 20.0), Triple("pause", 30.0, 60.0)), p.gaps())
    // the same day's next session goes on counting; another day starts again
    p.recorder.finish(p.at(80)); p.begin(90, session = "s2")
    same(false, p.recorder.rest("pause", p.at(91)))
    p.recorder.finish(p.at(92)); p.begin(95, session = "s3", day = "d2")
    same(true, p.recorder.rest("pause", p.at(96)))
  }

  case("R_2266_opening_the_app_again_does_not_end_a_pause_before_its_time") {
    val p = Phone()
    p.begin(0)
    p.recorder.rest("pause", p.at(10))
    p.begin(20) // killed meanwhile
    p.fix(21, 500)
    same("pause", p.recorder.state!!.quiet)
    p.recorder.goOn(p.at(25))
    same(listOf(Triple("pause", 10.0, 25.0)), p.gaps())
    same(emptyList(), p.points())
    p.recorder.rest("pause", p.at(30))
    p.begin(70)
    same(null, p.recorder.state!!.quiet)
    same(listOf(Triple("pause", 30.0, 60.0), Triple("app_stopped", 60.0, 70.0)), p.gaps().drop(1))
  }

  case("R_2266_a_phone_that_slept_past_the_end_of_a_pause_says_so_and_no_pause_is_allowed_without_the_rules") {
    val p = Phone()
    p.begin(0)
    p.recorder.rest("pause", p.at(10))
    p.recorder.tick(p.at(52))
    same(listOf(Triple("pause", 10.0, 40.0), Triple("app_stopped", 40.0, 52.0)), p.gaps())
    val q = Phone { it.copy(pauseMs = 0, pausesPerDay = 0) }
    q.begin(0)
    same(false, q.recorder.rest("pause", q.at(5)))
  }

  case("R_2267_a_break_keeps_nothing_and_is_no_gap") {
    val p = Phone()
    p.begin(0)
    p.fix(1, 0)
    p.recorder.rest("break", p.at(10))
    p.fix(20, 500)
    p.recorder.notice("location_off", p.at(25)) // switched off at lunch
    p.recorder.notice(null, p.at(30))
    same("break", p.recorder.state!!.quiet)
    p.recorder.goOn(p.at(70))
    p.fix(71, 900)
    same(listOf(1.0, 71.0), p.points())
    same(emptyList(), p.gaps())
  }

  case("R_2267_R_2263_location_off_battery_and_a_hidden_notification_are_gaps_and_nothing_is_kept_in_them") {
    for (kind in listOf("location_off", "battery", "app_stopped")) {
      val p = Phone()
      p.begin(0)
      p.fix(1, 0)
      p.recorder.notice(kind, p.at(10)); p.recorder.notice(kind, p.at(12))
      p.fix(15, 500)
      p.recorder.notice(null, p.at(30))
      p.fix(31, 900)
      same(listOf(1.0, 31.0), p.points())
      same(listOf(Triple(kind, 10.0, 30.0)), p.gaps())
    }
  }

  case("R_2266_a_pause_that_starts_while_location_is_off_ends_that_gap") {
    val p = Phone()
    p.begin(0)
    p.recorder.notice("location_off", p.at(5))
    p.recorder.rest("pause", p.at(8))
    p.recorder.goOn(p.at(12))
    p.recorder.notice("location_off", p.at(12))
    p.recorder.finish(p.at(14))
    same(listOf(Triple("location_off", 5.0, 8.0), Triple("pause", 8.0, 12.0), Triple("location_off", 12.0, 14.0)), p.gaps())
  }

  case("R_2267_an_app_that_was_killed_and_a_phone_that_was_restarted_are_told_apart") {
    val p = Phone()
    p.begin(0)
    p.fix(5, 0)
    p.begin(35)
    p.fix(36, 400)
    p.boot = 2; p.bootedAt = 50 * MIN
    p.begin(60)
    same(listOf(Triple("app_stopped", 5.0, 35.0), Triple("device_off", 36.0, 60.0)), p.gaps(61))
    p.fix(601, 900) // the end holds over a restart too
    same(false, p.recorder.state!!.open)
  }

  case("R_2267_a_session_that_ended_while_the_app_was_stopped_tells_the_time_lost_and_is_never_opened_again") {
    val p = Phone()
    p.begin(0, end = 200)
    p.fix(195, 0)
    p.recorder.finish(p.at(230), live = false)
    same(listOf(Triple("no_signal", 0.0, 195.0), Triple("app_stopped", 195.0, 200.0)), p.gaps())
    p.begin(240, end = 200)
    p.fix(241, 500)
    same(false, p.recorder.state!!.open)
    same(3, p.box.held())
  }

  case("R_2264_the_servers_later_words_change_the_end_and_the_rules_of_a_running_session_without_a_gap") {
    val p = Phone()
    p.begin(0)
    p.fix(5, 0)
    p.begin(9, end = 15, live = true)
    p.fix(11, 300)
    p.fix(16, 600)
    same(listOf(5.0, 11.0), p.points())
    same(emptyList(), p.gaps())
  }

  case("R_2267_a_check_in_the_phone_learnt_of_late_is_a_gap") {
    val p = Phone()
    p.begin(30, ago = 30)
    same(listOf(Triple("app_stopped", 0.0, 30.0)), p.gaps())
    p.fix(31, 0)
    same(1, p.points().size)
  }

  case("R_2264_the_location_permission_taken_away_ends_the_session_where_recording_last_worked") {
    val p = Phone()
    p.begin(0)
    p.fix(5, 0)
    p.recorder.lose(p.at(9))
    p.fix(12, 300)
    same(listOf(Triple("permission_off", 5.0, 9.0)), p.gaps())
    same(false, p.recorder.state!!.open)
    val q = Phone() // Android stops an app whose permission is taken away: it is seen at the next opening
    q.begin(0); q.fix(5, 0); q.begin(50, permitted = false)
    same(listOf(Triple("permission_off", 5.0, 50.0)), q.gaps())
    same(false, q.recorder.state!!.open)
  }

  case("R_2264_a_check_out_the_server_refused_goes_on_with_the_time_between_as_a_gap") {
    val p = Phone()
    p.begin(0); p.fix(5, 0)
    p.recorder.finish(p.at(8))
    p.fix(11, 300)
    p.begin(12); p.fix(13, 300)
    same(listOf(5.0, 13.0), p.points())
    same(listOf(Triple("app_stopped", 8.0, 12.0)), p.gaps())
  }

  case("R_2264_a_new_session_ends_the_one_before") {
    val p = Phone()
    p.begin(0); p.fix(5, 0)
    p.begin(200, session = "s2"); p.fix(201, 50)
    same(listOf("s1", "s1", "s2"), p.records(202).map { it["session"] })
  }

  case("R_2262_nothing_readable_is_in_a_file_and_a_damaged_line_costs_only_itself") {
    val p = Phone()
    p.begin(0)
    p.fix(5, 0); p.fix(11, 300); p.fix(17, 600)
    val files = p.folder.listFiles()!!
    same(setOf("records", "state"), files.map { it.name }.toSet())
    for (f in files) check(!Regex("24\\.8|67\\.0|s1").containsMatchIn(f.readText())) { "${f.name} can be read" }
    val records = File(p.folder, "records")
    records.writeText(records.readLines().let { listOf(it[0], it[1].dropLast(7), it[2]) }.joinToString("\n") + "\n")
    val read = p.box.first(10).map { r -> r?.let { TrailBox.read(it, p.at(20)) } }
    same(3, read.size); check(read[0] != null && read[1] == null && read[2] != null) { "$read" }
    p.box.drop(2)
    same(1, p.box.held())
  }

  case("R_2269_erased_means_no_file_no_key_and_nothing_goes_on") {
    val p = Phone()
    p.begin(0); p.fix(5, 0)
    p.box.erase()
    same(false, p.folder.exists()); same(false, p.sealer.key)
    p.fix(11, 300); p.recorder.finish(p.at(12)); p.recorder.notice("battery", p.at(13)); p.recorder.goOn(p.at(14))
    same(false, p.recorder.rest("pause", p.at(15)))
    same(false, p.folder.exists())
    p.box.erase() // again, as after a failed step
  }

  case("CR_199_whatever_happens_the_points_keep_the_rules_and_never_lie_in_a_gap_or_after_the_end") {
    val random = Random(8199)
    repeat(300) { round ->
      val p = Phone()
      p.begin(0, end = 200)
      var minute = 0.0
      repeat(80) {
        minute += random.nextDouble(0.1, 6.0)
        when (random.nextInt(12)) {
          0 -> p.recorder.rest("pause", p.at(minute))
          1 -> p.recorder.rest("break", p.at(minute))
          2, 3 -> p.recorder.goOn(p.at(minute))
          4 -> p.recorder.notice(listOf("location_off", "battery", null).random(random), p.at(minute))
          5 -> p.begin(minute, end = 200, live = random.nextBoolean())
          6 -> p.clockOff += random.nextLong(-50, 50) * MIN
          else -> p.fix(minute, random.nextInt(0, 2000), listOf(8.0, 60.0, 400.0).random(random))
        }
      }
      p.recorder.finish(p.at(minute))
      val now = p.at(minute).wall
      val points = p.records(minute).filter { "latitude" in it }.map { minute - (now - it["at"] as Double) / MIN }
      val gaps = p.records(minute).filter { "kind" in it }.map { (minute - (now - it["at"] as Double) / MIN) to (minute - (now - it["to"] as Double) / MIN) }
      check(points.all { it < 200 }) { "round $round: a point after the end" }
      check(points.zipWithNext().all { (a, b) -> b - a > 5 - 0.001 }) { "round $round: sooner than the interval $points" }
      for (g in gaps) check(points.none { it > g.first + 0.001 && it < g.second - 0.001 }) { "round $round: a point inside the gap $g: $points" }
      check(gaps.sortedBy { it.first }.zipWithNext().all { (a, b) -> b.first > a.second - 0.001 || abs(b.first - a.first) < 0.001 }) { "round $round: gaps over each other $gaps" }
    }
  }

  // The service keeps one box for its whole life; what it remembers must be what the files say, and a position must not cost a read of them.
  case("R_2262_what_the_service_remembers_is_what_the_files_say_and_a_position_reads_nothing") {
    val random = Random(2262)
    val p = Phone()
    val box = TrailBox(p.folder, p.sealer)
    val service = TrailRecorder(box) { a, b, c, d -> hypot((c - a) * 111_320, (d - b) * 111_320 * cos(Math.toRadians(a))) }
    p.begin(0, end = 500)
    box.state()
    var minute = 0.0
    repeat(200) {
      minute += random.nextDouble(0.1, 3.0)
      val opened = p.sealer.opened
      when (random.nextInt(8)) {
        0 -> service.rest("pause", p.at(minute))
        1 -> service.goOn(p.at(minute))
        2 -> service.notice(listOf("location_off", null).random(random), p.at(minute))
        else -> service.fix(p.at(minute), 24.86 + random.nextInt(0, 2000) / 111_320.0, 67.01, 8.0, false)
      }
      same(opened, p.sealer.opened)
      same(TrailBox(p.folder, p.sealer).state(), box.state())
    }
    service.finish(p.at(minute))
    same(false, TrailBox(p.folder, p.sealer).state()!!.open)
    box.erase()
    same(null, box.state())
  }

  case("R_2278_a_phone_that_cannot_write_loses_nothing_it_had_and_tells_the_gap_afterwards") {
    val p = Phone()
    val box = TrailBox(p.folder, p.sealer)
    val service = TrailRecorder(box) { _, _, _, _ -> 1000.0 }
    p.begin(0)
    service.fix(p.at(5), 24.86, 67.0, 8.0, false)
    p.sealer.broken = true
    check(runCatching { service.fix(p.at(10), 24.87, 67.0, 8.0, false) }.isFailure) { "the failure was hidden" }
    same(TrailBox(p.folder, p.sealer).state(), box.state())
    p.sealer.broken = false
    p.begin(30) // the app opened again, the service had stopped
    same(listOf(5.0), p.points())
    same(listOf(Triple("app_stopped", 5.0, 30.0)), p.gaps())
  }

  println("trail recorder: $passed checks passed")
}

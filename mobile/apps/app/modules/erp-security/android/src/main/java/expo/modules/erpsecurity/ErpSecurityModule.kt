package expo.modules.erpsecurity

import android.Manifest
import android.content.Context
import android.content.RestrictionsManager
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.graphics.Color
import android.graphics.pdf.PdfRenderer
import android.location.Location
import android.location.LocationListener
import android.location.LocationManager
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.ParcelFileDescriptor
import android.util.Base64
import android.view.WindowManager
import expo.modules.kotlin.Promise
import expo.modules.kotlin.functions.Queues
import expo.modules.kotlin.modules.Module
import expo.modules.kotlin.modules.ModuleDefinition
import java.io.ByteArrayOutputStream
import java.io.File

/**
 * Slice S1.65b (MSEC-05, MSEC-10, MSEC-15): what the app needs from Android that no approved library gives.
 * - `managedConfig`: the app restrictions the company's device management pushed (Android Enterprise; keys in res/xml/app_restrictions.xml). Strings only.
 * - `setSecureWindow`: FLAG_SECURE on the app's window: no screenshots or screen recording, and a blank picture in the task switcher.
 * - `riskSignals`: the standard platform checks for a rooted phone and an emulator, as booleans (the server decides what they mean, S1.61a).
 * - `locationServicesEnabled`, `currentPosition` (slice S1.68a, R-1015): one position fix for an attendance punch, in the FOREGROUND only, from Android's own location service
 *   (GPS and network providers; no Google Play services library, R-813). It listens until the fix is good enough or the time is up, then stops listening at once. The app never
 *   asks for background location (the permission is blocked in app.json). The position goes only to the caller: it is never logged or kept here.
 * - `renderPdfPage` (slice S1.68c, R-1117): one page of a PDF as a PNG, drawn by Android's own PdfRenderer (no library). The file arrives as base64, is written to a private temporary file for the
 *   renderer and deleted before the answer; nothing is kept and nothing is logged.
 * Nothing here reads a hardware identifier, a biometric template or any personal value other than that one requested position.
 */
class ErpSecurityModule : Module() {
  override fun definition() = ModuleDefinition {
    Name("ErpSecurity")

    Function("managedConfig") {
      val context = appContext.reactContext ?: return@Function emptyMap<String, String>()
      val manager = context.getSystemService(Context.RESTRICTIONS_SERVICE) as? RestrictionsManager
        ?: return@Function emptyMap<String, String>()
      val bundle: Bundle = manager.applicationRestrictions ?: return@Function emptyMap<String, String>()
      val out = mutableMapOf<String, String>()
      for (key in listOf("tenant_host", "tenant_code")) {
        bundle.getString(key)?.let { out[key] = it }
      }
      out
    }

    AsyncFunction("setSecureWindow") { enabled: Boolean ->
      val window = appContext.currentActivity?.window ?: return@AsyncFunction false
      if (enabled) {
        window.addFlags(WindowManager.LayoutParams.FLAG_SECURE)
      } else {
        window.clearFlags(WindowManager.LayoutParams.FLAG_SECURE)
      }
      true
    }.runOnQueue(Queues.MAIN)

    Function("riskSignals") {
      mapOf("rooted" to rooted(), "emulator" to emulator())
    }

    Function("locationServicesEnabled") {
      val manager = appContext.reactContext?.getSystemService(Context.LOCATION_SERVICE) as? LocationManager ?: return@Function false
      enabledProviders(manager).isNotEmpty()
    }

    AsyncFunction("currentPosition") { timeoutMs: Int, goodEnoughM: Double, promise: Promise ->
      val context = appContext.reactContext
      val manager = context?.getSystemService(Context.LOCATION_SERVICE) as? LocationManager
      val fine = context?.checkSelfPermission(Manifest.permission.ACCESS_FINE_LOCATION) == PackageManager.PERMISSION_GRANTED
      val coarse = context?.checkSelfPermission(Manifest.permission.ACCESS_COARSE_LOCATION) == PackageManager.PERMISSION_GRANTED
      // Review S1.68 L1: the GPS provider needs precise location; with approximate only, the network provider is asked alone.
      val providers = if (manager == null || !(fine || coarse)) emptyList() else enabledProviders(manager).filter { fine || it != LocationManager.GPS_PROVIDER }
      if (manager == null || providers.isEmpty()) {
        promise.resolve(null)
        return@AsyncFunction
      }
      val handler = Handler(Looper.getMainLooper())
      var best: Location? = null
      var finished = false
      lateinit var listener: LocationListener
      val finish = {
        if (!finished) {
          finished = true
          manager.removeUpdates(listener)
          handler.removeCallbacksAndMessages(null)
          promise.resolve(best?.let { answer(it) })
        }
      }
      listener = object : LocationListener {
        override fun onLocationChanged(location: Location) {
          val current = best
          if (current == null || !current.hasAccuracy() || (location.hasAccuracy() && location.accuracy < current.accuracy)) {
            best = location
          }
          if (location.hasAccuracy() && location.accuracy <= goodEnoughM) {
            finish()
          }
        }

        @Deprecated("Deprecated in Android 10; kept for the older versions the app supports")
        override fun onStatusChanged(provider: String?, status: Int, extras: Bundle?) {}

        override fun onProviderEnabled(provider: String) {}

        override fun onProviderDisabled(provider: String) {}
      }
      var listening = 0
      for (provider in providers) {
        try {
          manager.requestLocationUpdates(provider, 0L, 0f, listener, Looper.getMainLooper())
          listening++
        } catch (e: SecurityException) {
          // this provider is not allowed: the others still answer
        } catch (e: IllegalArgumentException) {
          // this provider is not on the phone
        }
      }
      if (listening == 0) {
        finished = true
        manager.removeUpdates(listener)
        promise.resolve(null)
        return@AsyncFunction
      }
      handler.postDelayed({ finish() }, timeoutMs.coerceIn(1_000, 120_000).toLong())
    }.runOnQueue(Queues.MAIN)

    AsyncFunction("renderPdfPage") { pdfBase64: String, page: Int, widthPx: Int ->
      renderPage(pdfBase64, page, widthPx)
    }
  }

  /** Draws page [page] (counted from 0) of the PDF at [widthPx] pixels wide; null when the file is not a readable PDF or the page is not there. */
  private fun renderPage(base64: String, page: Int, widthPx: Int): Map<String, Any>? {
    val context = appContext.reactContext ?: return null
    val temp = File.createTempFile("view", ".pdf", context.cacheDir)
    return try {
      temp.writeBytes(Base64.decode(base64, Base64.DEFAULT))
      val descriptor = ParcelFileDescriptor.open(temp, ParcelFileDescriptor.MODE_READ_ONLY)
      val renderer = PdfRenderer(descriptor)
      try {
        val count = renderer.pageCount
        if (page < 0 || page >= count) {
          null
        } else {
          val current = renderer.openPage(page)
          try {
            val width = widthPx.coerceIn(200, 2400)
            val height = (width.toDouble() * current.height / current.width).toInt().coerceAtLeast(1)
            val bitmap = Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888)
            bitmap.eraseColor(Color.WHITE)
            current.render(bitmap, null, null, PdfRenderer.Page.RENDER_MODE_FOR_DISPLAY)
            val out = ByteArrayOutputStream()
            bitmap.compress(Bitmap.CompressFormat.PNG, 100, out)
            mapOf("pageCount" to count, "png" to Base64.encodeToString(out.toByteArray(), Base64.NO_WRAP))
          } finally {
            current.close()
          }
        }
      } finally {
        renderer.close()
        descriptor.close()
      }
    } catch (e: Exception) {
      null
    } finally {
      temp.delete()
    }
  }

  private fun enabledProviders(manager: LocationManager): List<String> =
    listOf(LocationManager.GPS_PROVIDER, LocationManager.NETWORK_PROVIDER).filter {
      try {
        manager.isProviderEnabled(it)
      } catch (e: IllegalArgumentException) {
        false
      }
    }

  /** The fix as the app needs it: the position, its accuracy in metres, and whether Android says it came from a mock provider (the server decides what that means). */
  private fun answer(location: Location): Map<String, Any> {
    val mock = if (Build.VERSION.SDK_INT >= 31) location.isMock else @Suppress("DEPRECATION") location.isFromMockProvider
    return mapOf(
      "latitude" to location.latitude,
      "longitude" to location.longitude,
      "accuracyM" to (if (location.hasAccuracy()) location.accuracy.toDouble() else -1.0),
      "mock" to mock,
    )
  }

  private fun emulator(): Boolean {
    val fingerprint = Build.FINGERPRINT.lowercase()
    val hardware = Build.HARDWARE.lowercase()
    val product = Build.PRODUCT.lowercase()
    val model = Build.MODEL.lowercase()
    return fingerprint.startsWith("generic") || fingerprint.contains("emulator") ||
      hardware.contains("goldfish") || hardware.contains("ranchu") ||
      product.contains("sdk_gphone") || product.startsWith("sdk") || product.contains("emulator") ||
      model.contains("android sdk built for") || model.contains("emulator")
  }

  private fun rooted(): Boolean {
    if (Build.TAGS?.contains("test-keys") == true) {
      return true
    }
    val paths = listOf(
      "/system/app/Superuser.apk", "/sbin/su", "/system/bin/su", "/system/xbin/su", "/data/local/xbin/su", "/data/local/bin/su",
      "/system/sd/xbin/su", "/system/bin/failsafe/su", "/data/local/su", "/su/bin/su", "/system/xbin/daemonsu", "/data/adb/magisk",
    )
    return paths.any { File(it).exists() }
  }
}

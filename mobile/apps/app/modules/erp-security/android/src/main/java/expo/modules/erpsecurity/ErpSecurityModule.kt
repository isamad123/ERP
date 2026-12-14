package expo.modules.erpsecurity

import android.content.Context
import android.content.RestrictionsManager
import android.os.Build
import android.os.Bundle
import android.view.WindowManager
import expo.modules.kotlin.functions.Queues
import expo.modules.kotlin.modules.Module
import expo.modules.kotlin.modules.ModuleDefinition
import java.io.File

/**
 * Slice S1.65b (MSEC-05, MSEC-10, MSEC-15): what the app needs from Android that no approved library gives.
 * - `managedConfig`: the app restrictions the company's device management pushed (Android Enterprise; keys in res/xml/app_restrictions.xml). Strings only.
 * - `setSecureWindow`: FLAG_SECURE on the app's window: no screenshots or screen recording, and a blank picture in the task switcher.
 * - `riskSignals`: the standard platform checks for a rooted phone and an emulator, as booleans (the server decides what they mean, S1.61a).
 * Nothing here reads a hardware identifier, a biometric template or any personal value.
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

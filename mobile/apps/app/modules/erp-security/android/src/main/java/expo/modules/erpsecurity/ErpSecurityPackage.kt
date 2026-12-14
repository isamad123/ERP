package expo.modules.erpsecurity

import android.app.Application
import android.content.Context
import com.facebook.react.modules.network.OkHttpClientFactory
import com.facebook.react.modules.network.OkHttpClientProvider
import expo.modules.core.interfaces.ApplicationLifecycleListener
import expo.modules.core.interfaces.Package

/**
 * Slice S1.65b (MSEC-01, item 6): the HTTP client of the app's `fetch` never follows a redirect, so a password or token is never re-sent to a host other
 * than the fixed one; the client layer refuses a 3xx answer. Certificates are checked against the system's trust anchors only (network_security_config.xml).
 */
class ErpSecurityPackage : Package {
  override fun createApplicationLifecycleListeners(context: Context): List<ApplicationLifecycleListener> =
    listOf(object : ApplicationLifecycleListener {
      override fun onCreate(application: Application) {
        OkHttpClientProvider.setOkHttpClientFactory(OkHttpClientFactory {
          OkHttpClientProvider.createClientBuilder().followRedirects(false).followSslRedirects(false).build()
        })
      }
    })
}

# The SignalR Java client reflects over its own types and uses Gson internally.
# DTOs never go through Gson (kotlinx.serialization owns them via the JsonElement boundary),
# so the keep rules stay limited to the signalr package and Gson's TypeToken.
-keep class com.microsoft.signalr.** { *; }

# Gson TypeToken: generic signatures must survive R8.
-keepattributes Signature
-keepattributes *Annotation*
-keep class com.google.gson.reflect.TypeToken { *; }
-keep class * extends com.google.gson.reflect.TypeToken

# Optional dependencies the signalr client / OkHttp reference but that are not on the classpath.
-dontwarn org.slf4j.**
-dontwarn io.reactivex.rxjava3.**
-dontwarn org.bouncycastle.**
-dontwarn org.conscrypt.**
-dontwarn org.openjsse.**
-dontwarn javax.annotation.**

# kotlinx.serialization ships its own consumer rules.

# R8 rules for the release build (isMinifyEnabled + isShrinkResources).
#
# Nothing else needs keeping:
# - Compose, AndroidX and kotlinx.serialization ship their own consumer rules. Message classes use compile-time
#   serializers (reified ProtoJson.encode/decode), so JSON keys never depend on class or field names.
# - Camera2, MediaCodec, AudioRecord, NSD and the Android Keystore are framework APIs.
# - App, MainActivity and CamService are kept through the manifest.
# - No reflection, JNI or Class.forName in app code. Add a -keep here if that changes.

# Readable stack traces from users: keep line numbers, retrace with the release's mapping.txt.
-keepattributes SourceFile,LineNumberTable
-renamesourcefileattribute SourceFile

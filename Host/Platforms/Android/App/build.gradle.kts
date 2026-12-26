import java.awt.Image
import java.awt.image.BufferedImage
import javax.imageio.ImageIO

plugins {
    id("com.android.library") version "9.5.3"
}

abstract class LauncherIcon : DefaultTask() {
    @get:InputFile abstract val png: RegularFileProperty
    @get:OutputDirectory abstract val resources: DirectoryProperty

    @TaskAction fun generateIcons() {
        val master = ImageIO.read(png.get().asFile)
        // Legacy launcher icons are 48 dp at each display density.
        for ((density, pixels) in mapOf("mdpi" to 48, "hdpi" to 72, "xhdpi" to 96, "xxhdpi" to 144, "xxxhdpi" to 192)) {
            val icon = BufferedImage(pixels, pixels, BufferedImage.TYPE_INT_ARGB)
            val graphics = icon.createGraphics()
            try {
                graphics.drawImage(master.getScaledInstance(pixels, pixels, Image.SCALE_AREA_AVERAGING), 0, 0, null)
            } finally {
                graphics.dispose()
            }
            val output = resources.file("mipmap-$density/android.png").get().asFile
            output.parentFile.mkdirs()
            ImageIO.write(icon, "png", output)
        }
    }
}

androidComponents.onVariants { variant ->
    val icon = tasks.register<LauncherIcon>("prepare${variant.name.replaceFirstChar(Char::uppercase)}Icon") {
        png.set(layout.projectDirectory.file("../../../../Assets/android.png"))
    }
    variant.sources.res!!.addGeneratedSourceDirectory(icon, LauncherIcon::resources)
}

android {
    namespace = "dev.orisumi.ui"
    compileSdk {
        version = release(37)
    }
    buildToolsVersion = "37.0.0"
    sourceSets["main"].kotlin.directories.add("../../../../Collectors/Android/Native")
    defaultConfig {
        minSdk = 29
        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"
    }
}

// The versions the packages in Orisumi.App.Android.csproj carry. Only those end up in the APK.
dependencies {
    implementation("com.google.android.material:material:1.14.0")
    implementation("androidx.swiperefreshlayout:swiperefreshlayout:1.2.0")
    implementation("dev.rikka.shizuku:api:13.1.5")
    implementation("dev.rikka.shizuku:aidl:13.1.5")
    implementation("dev.rikka.shizuku:provider:13.1.5")
    androidTestImplementation("androidx.test:runner:1.6.2")
    androidTestImplementation("androidx.test.ext:junit:1.2.1")
}

// swift-tools-version: 6.2

import PackageDescription

let package = Package(
    name: "IPhoneCamCore",
    platforms: [.iOS(.v26), .macOS(.v15)],
    products: [
        .library(name: "IPhoneCamCore", targets: ["IPhoneCamCore"]),
    ],
    dependencies: [
        // Linux test builds only. On Apple platforms the code imports CryptoKit, so the app links no third-party code.
        .package(url: "https://github.com/apple/swift-crypto.git", "3.0.0"..<"5.0.0"),
    ],
    targets: [
        .target(
            name: "IPhoneCamCore",
            dependencies: [
                .product(name: "Crypto", package: "swift-crypto", condition: .when(platforms: [.linux])),
            ]
        ),
        .testTarget(name: "IPhoneCamCoreTests", dependencies: ["IPhoneCamCore"]),
    ]
)

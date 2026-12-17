// swift-tools-version: 6.2

import PackageDescription

let package = Package(
    name: "IPhoneCam",
    platforms: [.iOS(.v26)],
    products: [
        // xtool's planner only accepts automatic library products: never add `type:`.
        .library(name: "IPhoneCam", targets: ["IPhoneCam"]),
    ],
    dependencies: [
        .package(path: "Packages/IPhoneCamCore"),
    ],
    targets: [
        .target(
            name: "IPhoneCam",
            dependencies: [.product(name: "IPhoneCamCore", package: "IPhoneCamCore")]
        ),
    ]
)

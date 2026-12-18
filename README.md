# XCam

### AI-Powered Video Analytics & Intelligent Surveillance Platform

![Language](https://img.shields.io/badge/Language-C%23-512BD4)
![Framework](https://img.shields.io/badge/Framework-WPF-blue)
![Platform](https://img.shields.io/badge/Platform-Windows-0078D4)
![Technology](https://img.shields.io/badge/Technology-Artificial%20Intelligence-orange)
![Camera](https://img.shields.io/badge/Camera-Multi--Brand-green)

**See beyond surveillance. Turn video into intelligence.**

## Overview

XCam is an AI-powered video analytics and intelligent surveillance desktop application developed using C# and Windows Presentation Foundation (WPF).

Designed to transform conventional CCTV streams into actionable information, XCam combines live video monitoring with artificial intelligence, computer vision, object detection, and automated counting capabilities.

XCam supports multiple cameras across different brands, enabling organizations to leverage compatible existing CCTV infrastructure without being restricted to a single camera manufacturer.

## Key Features

| Feature | Description |
| --- | --- |
| Live CCTV monitoring | Receive and display live video streams from compatible CCTV cameras. |
| Multi-camera support | Monitor multiple camera feeds within a single application. |
| Cross-brand compatibility | Connect compatible cameras from different manufacturers. |
| AI object detection | Identify supported objects within video streams using artificial intelligence. |
| People detection and counting | Detect and count people within monitored scenes. |
| Vehicle detection | Identify vehicles within camera feeds. |
| Animal recognition | Recognize supported animal categories using AI. |
| In/Out counter | Count movement entering and exiting monitored areas. |
| Windows desktop interface | Native desktop application built with C# and WPF. |

## AI Video Analytics

### People Counting

Automatically detect and count people in monitored areas. Suitable for visitor counting, pedestrian monitoring, retail analytics, and facility management.

### Vehicle Detection

Identify vehicles within CCTV streams for applications such as parking monitoring, traffic observation, and industrial facility monitoring.

### Animal Recognition

Recognize supported animal categories in camera footage for environmental monitoring, agricultural applications, and property observation.

### In/Out Counting

Analyze directional movement to distinguish entry and exit events. Useful for monitoring entrances, exits, pedestrian flow, and vehicle access points.

## Technology Stack

| Component | Technology |
| --- | --- |
| Programming language | C# |
| User interface | Windows Presentation Foundation (WPF) |
| Application platform | Microsoft Windows / .NET |
| Video input | Compatible CCTV camera streams |
| Analytics | Artificial intelligence and computer vision |
| Detection | AI-based object detection and recognition |
| Counting | Automated people and directional counting |

## Conceptual Architecture

```mermaid
flowchart TD
    A[CCTV Camera 1] --> D[Video Stream Input]
    B[CCTV Camera 2] --> D
    C[Additional Cameras] --> D
    D --> E[Video Processing]
    E --> F[AI Detection Engine]
    F --> G[People Counting]
    F --> H[Vehicle Detection]
    F --> I[Animal Recognition]
    F --> J[In / Out Counting]
    G --> K[XCam WPF Interface]
    H --> K
    I --> K
    J --> K
    E --> K
```

The diagram illustrates the conceptual processing flow rather than the exact internal implementation.

## Potential Applications

- **Manufacturing:** Personnel movement and facility monitoring.
- **Retail:** Visitor counting and customer flow analysis.
- **Commercial buildings:** Entrance and exit monitoring.
- **Parking facilities:** Vehicle detection and observation.
- **Warehouses:** Personnel and vehicle movement monitoring.
- **Agriculture:** Animal recognition and property monitoring.
- **Smart cities:** Pedestrian and traffic observation.
- **Security operations:** AI-assisted CCTV monitoring.

## Camera Compatibility

XCam is designed to work with compatible CCTV cameras from multiple manufacturers. Actual compatibility depends on the camera's supported streaming protocol, video encoding, authentication requirements, and XCam's implemented stream integrations.

## Getting Started

### Prerequisites

- A compatible Microsoft Windows computer.
- Visual Studio with the .NET desktop development workload for building from source.
- The .NET version required by the XCam project.
- Access to compatible CCTV camera streams.
- Required AI models, inference runtimes, and video processing dependencies as specified by the project.

### Build from Source

1. Obtain the XCam source code.
2. Open the solution file (`.sln`) in Visual Studio.
3. Restore the required NuGet packages.
4. Configure any required AI models and video processing dependencies.
5. Build and run the application.
6. Configure compatible camera connections and available analytics features.

Exact dependency versions and configuration instructions should be documented according to the actual project implementation.

## Proposed Development Roadmap

The following are potential future enhancements, not confirmed existing features.

- [ ] Advanced object tracking and configurable detection zones.
- [ ] Occupancy analytics and historical reporting.
- [ ] AI-based event notifications.
- [ ] GPU-accelerated inference and performance optimization.
- [ ] Camera health and connectivity monitoring.
- [ ] Centralized multi-site monitoring.
- [ ] Analytics dashboard and data export.
- [ ] REST API and third-party system integration.
- [ ] Additional AI detection models and object categories.

## Privacy and Responsible Use

XCam should be deployed in accordance with applicable privacy, data protection, and surveillance regulations. Camera credentials and video data should be protected against unauthorized access.

AI detection and counting accuracy may vary depending on lighting, camera placement, image quality, occlusion, and model capabilities. Analytics results should not be treated as infallible or used as the sole basis for critical safety or security decisions.

## Project Vision

XCam aims to bridge the gap between traditional CCTV surveillance and modern artificial intelligence by providing a flexible, camera-independent platform for intelligent video monitoring and analytics.

The long-term vision is to transform existing camera infrastructure into a valuable source of operational intelligence, supporting smarter decisions across industries.

## License

License information has not yet been specified.

---

**XCam — See. Detect. Count. Understand.**

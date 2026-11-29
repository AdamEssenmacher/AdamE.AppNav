import SwiftUI

public struct PageScreen: View {
    let model: PageModel

    public init(model: PageModel) { self.model = model }

    public var body: some View {
        if let splitProbe, model.title == "home" {
            SplitHome(context: splitProbe)
        } else if let splitProbe, ["game-a", "game-b"].contains(model.title) {
            SplitGame(title: model.title, context: splitProbe)
        } else if let gameProbe, model.title == "home-detail" {
            GameRows(context: gameProbe)
        } else if let gameProbe, model.title == "game" {
            GameDestination(kind: .managed, context: gameProbe)
        } else {
            defaultPage
        }
    }

    private var defaultPage: some View {
        VStack(spacing: 20) {
            Text(model.title)
                .font(.largeTitle)
                .accessibilityIdentifier("page-" + model.title)
            if model.title == "edit", let gameProbe {
                if #available(iOS 18, *) {
                    reviewButton(gameProbe).matchedTransitionSource(id: "review-cover", in: gameProbe.namespace)
                } else {
                    reviewButton(gameProbe)
                }
            }
            if Self.probesFullScreen, let gameProbe, ["fade-sheet", "review"].contains(model.title) {
                Text(gameProbe.status).accessibilityIdentifier("probe-modal-status")
                Button("Replace modal") {
                    gameProbe.replaceModal(model.title == "fade-sheet" ? "open-modal" : "open-fade-sheet")
                }
                .accessibilityIdentifier(model.title == "fade-sheet" ? "probe-replace-with-sheet" : "probe-replace-with-cover")
            }
            if model.title == "fade-sheet" {
                Button("Dismiss") { dismiss() }
                    .accessibilityIdentifier("probe-dismiss-fade-sheet")
            }
        }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        .background {
            if model.title == "fade-sheet", let gameProbe {
                Color.orange
                    .background(FadeSheetFrameProbe(trace: gameProbe.trace))
            }
        }
            .overlay {
            if Self.probesFullScreen && model.title == "fade-sheet" {
                GeometryReader { geometry in
                    Color.clear.accessibilityElement()
                        .accessibilityLabel("Modal bounds")
                        .accessibilityIdentifier("probe-modal-bounds")
                        .frame(width: geometry.size.width, height: geometry.size.height)
                }
                .ignoresSafeArea()
                .allowsHitTesting(false)
            }
        }
        .navigationTitle(model.title)
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                if model.title == "edit" {
                    ToolbarItem(placement: .confirmationAction) {
                        Button("Done") { dismiss() }
                    }
                }
            }
    }

    private func reviewButton(_ context: GameProbeContext) -> some View {
        Button("Review", action: context.pushReview)
            .buttonStyle(.borderedProminent)
            .accessibilityIdentifier("probe-push-review")
    }

    private static let probesFullScreen = ProcessInfo.processInfo.arguments.contains("--probe-full-screen")

    @Environment(\.dismiss) private var dismiss
    @Environment(\.gameProbe) private var gameProbe
    @Environment(\.splitProbe) private var splitProbe
}
